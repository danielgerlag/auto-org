using System.Text;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace AutoOrg.Server;

/// <summary>
/// HTTP contract for `.aorg` <c>File</c> storage and multipart ingress:
/// - <c>POST /v1/files</c> (or <c>/v1/orgs/{orgId}/files</c>) uploads a file (raw stream or multipart/form-data) and returns an <see cref="OrgFile"/> descriptor.
/// - <c>GET /v1/files/{fileId}</c> (or <c>/v1/orgs/{orgId}/files/{fileId}</c>) streams the stored file bytes.
/// - <see cref="TryReadIngressAsync"/> handles single-request <c>multipart/form-data</c> on <c>POST /v1/ingress/{target}/{msgType}</c>.
/// </summary>
internal static class FilesHttp
{
    private const string DefaultRoute = "/v1/files";
    private const int MaxMultipartParts = 64;
    private static string OrgRoute(string orgId) => $"/v1/orgs/{Uri.EscapeDataString(orgId)}/files";

    /// <remarks>An org's own policy decides who may use its files, so it is found before the credential is checked.</remarks>
    public static void MapEndpoints(OrgRoutes routes)
    {
        routes.App.MapPost(routes.Prefix + "/files", (Delegate)((HttpContext ctx) => routes.WithOrgAsync(ctx, org =>
            HandleUploadAsync(ctx, org.Engine.Files, org.Engine.FileScope, org.Security, org.OrgId is null ? DefaultRoute : OrgRoute(org.OrgId), ctx.RequestAborted))));

        routes.App.MapGet(routes.Prefix + "/files/{fileId}", (string fileId, HttpContext ctx) => routes.WithOrgAsync(ctx, org =>
            HandleDownloadAsync(ctx, org.Engine.Files, org.Engine.FileScope, fileId, org.Security, ctx.RequestAborted)));
    }

    private static async Task<IResult> HandleUploadAsync(
        HttpContext ctx,
        IFileStore files,
        string scope,
        ServerSecurityPolicy security,
        string routePrefix,
        CancellationToken ct)
    {
        if (!AuthorizeFileAccess(ctx, security))
            return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);

        var multipart = IsMultipart(ctx.Request.ContentType, out var boundary);
        if (multipart)
        {
            var limit = files.MaxBytes > long.MaxValue - 64 * 1024 ? long.MaxValue : files.MaxBytes + 64 * 1024;
            if (ctx.Request.ContentLength is { } length && length > limit)
            {
                RaiseRequestBodyLimit(ctx, null);
                return TooLarge(files.MaxBytes);
            }
            RaiseRequestBodyLimit(ctx, limit);
        }
        else
        {
            // Raw uploads are bounded by the store itself, including chunked bodies. A lower Kestrel limit would
            // abort the connection before we can return a structured 413 for a known oversized Content-Length.
            RaiseRequestBodyLimit(ctx, null);
            if (ctx.Request.ContentLength is { } length && length > files.MaxBytes)
                return TooLarge(files.MaxBytes);
        }

        try
        {
            OrgFile stored;
            if (multipart)
            {
                stored = await ReadSingleMultipartFileAsync(ctx, files, scope, boundary!, ct).ConfigureAwait(false);
            }
            else
            {
                var mediaType = ctx.Request.ContentType;
                if (string.IsNullOrWhiteSpace(mediaType))
                    mediaType = "application/octet-stream";
                var filename = ctx.Request.Headers["X-Filename"].FirstOrDefault()
                    ?? ctx.Request.Query["filename"].FirstOrDefault();
                stored = await files.PutAsync(scope, ctx.Request.Body, mediaType, filename, ct).ConfigureAwait(false);
            }

            ctx.Response.Headers.Location = $"{routePrefix}/{stored.Id}";
            return Results.Json(stored, statusCode: StatusCodes.Status201Created);
        }
        catch (FileStoreException ex)
        {
            return MapError(ctx, ex);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge(files.MaxBytes);
        }
    }

    private static async Task<IResult> HandleDownloadAsync(
        HttpContext ctx,
        IFileStore files,
        string scope,
        string fileId,
        ServerSecurityPolicy security,
        CancellationToken ct)
    {
        if (!AuthorizeFileAccess(ctx, security))
            return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);

        try
        {
            var opened = await files.OpenReadAsync(scope, fileId, ct).ConfigureAwait(false);
            if (opened is null)
                return Results.Json(new { ok = false, error = $"File '{fileId}' not found." }, statusCode: 404);

            var (desc, stream) = opened.Value;
            ctx.Response.Headers.ETag = $"\"{desc.Sha256}\"";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // Always force attachment disposition so untrusted HTML/SVG uploads cannot execute inline on the /ui origin.
            var fileDownloadName = string.IsNullOrWhiteSpace(desc.Filename) ? desc.Id : desc.Filename;
            return Results.Stream(stream, contentType: desc.MediaType, fileDownloadName: fileDownloadName, enableRangeProcessing: true);
        }
        catch (FileStoreException ex)
        {
            return MapError(ctx, ex);
        }
    }

    public sealed record ParsedIngressBody(
        string RawEnvelopeJson,
        JsonObject EnvelopeObject,
        Dictionary<string, object?> Payload,
        IReadOnlyList<string> UploadedFileIds);

    /// <summary>
    /// Reads either a standard JSON ingress request or a <c>multipart/form-data</c> request containing an
    /// <c>envelope</c> JSON part plus named file parts. Uploaded file parts are streamed into <paramref name="files"/>
    /// and their <see cref="OrgFile"/> descriptors are merged into <c>payload</c>.
    /// </summary>
    public static async Task<(ParsedIngressBody? Body, IngressRefusal? Refusal)> TryReadIngressAsync(
        HttpContext ctx,
        OrgSpec spec,
        string msgType,
        IFileStore files,
        string scope,
        ServerSecurityPolicy security,
        CancellationToken ct)
    {
        if (!IsMultipart(ctx.Request.ContentType, out var boundary))
        {
            var (tooLarge, rawBody) = await ServerSecurityPolicy.TryReadBoundedBodyAsync(ctx, ct).ConfigureAwait(false);
            if (tooLarge)
                return (null, new IngressRefusal(413, $"Request body exceeds maximum size ({ServerSecurityPolicy.MaxIngressBodyBytes} bytes)."));
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr, rejectDuplicateProperties: true))
                return (null, InvalidEnvelope(ctx, security, rawBody, parseErr));
            if (!ReadEnvelopePayload(obj!, allowMissingPayload: false, out var payload, out var fieldErr))
                return (null, InvalidEnvelope(ctx, security, rawBody, fieldErr));
            return (new ParsedIngressBody(rawBody, obj!, payload, []), null);
        }

        // Multipart ingress: stream `envelope` (capped at 1 MiB) and file parts into IFileStore.
        RaiseRequestBodyLimit(ctx, ServerSecurityPolicy.MaxIngressBodyBytes + Math.Min(files.MaxBytes, 256L * 1024 * 1024) * 4);
        var uploadedIds = new List<string>();
        var filesByField = new Dictionary<string, List<OrgFile>>(StringComparer.Ordinal);
        var attachmentManifest = new List<(string FieldName, string Filename, string MediaType, long SizeBytes, string Sha256)>();
        string? rawEnvelope = null;

        try
        {
            var reader = new MultipartReader(boundary!, ctx.Request.Body);
            int partCount = 0;
            while (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is { } section)
            {
                if (++partCount > MaxMultipartParts)
                {
                    await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
                    return (null, new IngressRefusal(400, $"Multipart request exceeds maximum of {MaxMultipartParts} parts."));
                }
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd))
                    continue;
                var name = HeaderUtilities.RemoveQuotes(cd.Name).Value?.Trim();
                if (string.IsNullOrEmpty(name)) continue;

                var filename = HeaderUtilities.RemoveQuotes(cd.FileNameStar).Value
                    ?? HeaderUtilities.RemoveQuotes(cd.FileName).Value;

                if (string.Equals(name, "envelope", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(filename))
                {
                    var (tooLarge, text) = await ReadBoundedStreamTextAsync(section.Body, ServerSecurityPolicy.MaxIngressBodyBytes, ct).ConfigureAwait(false);
                    if (tooLarge)
                    {
                        await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
                        return (null, new IngressRefusal(413, $"Envelope part exceeds maximum size ({ServerSecurityPolicy.MaxIngressBodyBytes} bytes)."));
                    }
                    rawEnvelope = text;
                }
                else
                {
                    var mediaType = string.IsNullOrWhiteSpace(section.ContentType)
                        ? "application/octet-stream"
                        : section.ContentType;
                    var stored = await files.PutAsync(scope, section.Body, mediaType, filename, ct).ConfigureAwait(false);
                    uploadedIds.Add(stored.Id);
                    attachmentManifest.Add((name, stored.Filename ?? "", stored.MediaType, stored.SizeBytes, stored.Sha256));
                    if (!filesByField.TryGetValue(name, out var list))
                        filesByField[name] = list = [];
                    list.Add(stored);
                }
            }
        }
        catch (FileStoreException ex)
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            return (null, Refusal(ex));
        }
        catch (InvalidDataException ex)
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            return (null, new IngressRefusal(400, $"Malformed multipart request: {ex.Message}"));
        }
        catch
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            throw;
        }

        rawEnvelope ??= "{}";
        var signedBody = SignedRoleTaskVerifier.ComputeMultipartSigningBody(rawEnvelope, attachmentManifest);
        if (!ServerJsonHelpers.TryParseJsonObject(rawEnvelope, out var envObj, out var envErr, rejectDuplicateProperties: true))
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            return (null, InvalidEnvelope(ctx, security, signedBody, envErr));
        }
        if (!ReadEnvelopePayload(envObj!, allowMissingPayload: true, out var mergedPayload, out var fieldError))
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            return (null, InvalidEnvelope(ctx, security, signedBody, fieldError));
        }

        var msgDecl = spec.Messages.FirstOrDefault(m => string.Equals(m.Name, msgType, StringComparison.Ordinal));
        var fieldDecls = msgDecl?.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);

        foreach (var (fieldName, uploaded) in filesByField)
        {
            if (fieldDecls is not null && fieldDecls.TryGetValue(fieldName, out var fdecl))
            {
                if (OrgFile.IsFileListType(fdecl.TypeName))
                {
                    var existing = mergedPayload.TryGetValue(fieldName, out var cur) && cur is List<object?> existingList
                        ? existingList
                        : [];
                    foreach (var f in uploaded) existing.Add(f.ToDictionary());
                    mergedPayload[fieldName] = existing;
                }
                else
                {
                    mergedPayload[fieldName] = uploaded[^1].ToDictionary();
                }
            }
            else
            {
                mergedPayload[fieldName] = uploaded.Count == 1
                    ? (object)uploaded[0].ToDictionary()
                    : uploaded.Select(f => (object?)f.ToDictionary()).ToList();
            }
        }

        return (new ParsedIngressBody(signedBody, envObj!, mergedPayload, uploadedIds), null);
    }

    private static bool ReadEnvelopePayload(JsonObject envelope, bool allowMissingPayload, out Dictionary<string, object?> payload, out string error)
    {
        payload = new(StringComparer.Ordinal);
        error = "";
        foreach (var name in new[] { "sender", "correlationId", "envelopeId" })
        {
            if (envelope.TryGetPropertyValue(name, out var node) && (node is not JsonValue value || !value.TryGetValue<string>(out _)))
            {
                error = $"{name} must be a JSON string.";
                return false;
            }
        }
        if (!envelope.TryGetPropertyValue("payload", out var field))
        {
            if (allowMissingPayload) return true;
            error = "payload must be a JSON object.";
            return false;
        }
        if (field is not JsonObject obj)
        {
            error = "payload must be a JSON object.";
            return false;
        }
        payload = ServerJsonHelpers.ConvertPayload(obj);
        return true;
    }

    private static IngressRefusal InvalidEnvelope(HttpContext ctx, ServerSecurityPolicy security, string rawBody, string error)
        => !security.VerifyIngress(ctx, rawBody, out var authError)
            ? new IngressRefusal(401, authError)
            : new IngressRefusal(400, error, "invalid_payload");

    public static async Task CleanupAsync(IFileStore files, string scope, IReadOnlyList<string> fileIds)
    {
        foreach (var id in fileIds)
        {
            try { await files.DeleteAsync(scope, id, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private static bool AuthorizeFileAccess(HttpContext ctx, ServerSecurityPolicy security)
    {
        if (security.ReadAuthRequired)
            return security.AuthorizeRead(ctx);
        return security.LoopbackListenersOnly;
    }

    private static void RaiseRequestBodyLimit(HttpContext ctx, long? limitBytes)
    {
        var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false } && (limitBytes is null
            ? feature.MaxRequestBodySize is not null
            : feature.MaxRequestBodySize is null || feature.MaxRequestBodySize < limitBytes))
            feature.MaxRequestBodySize = limitBytes;
    }

    private static bool IsMultipart(string? contentType, out string? boundary)
    {
        boundary = null;
        if (string.IsNullOrWhiteSpace(contentType) || !MediaTypeHeaderValue.TryParse(contentType, out var parsed))
            return false;
        if (!string.Equals(parsed.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return false;
        var b = HeaderUtilities.RemoveQuotes(parsed.Boundary).Value;
        if (string.IsNullOrWhiteSpace(b))
            return false;
        boundary = b;
        return true;
    }

    private static async Task<OrgFile> ReadSingleMultipartFileAsync(
        HttpContext ctx,
        IFileStore files,
        string scope,
        string boundary,
        CancellationToken ct)
    {
        var reader = new MultipartReader(boundary, ctx.Request.Body);
        while (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd))
                continue;
            var filename = HeaderUtilities.RemoveQuotes(cd.FileNameStar).Value
                ?? HeaderUtilities.RemoveQuotes(cd.FileName).Value;
            var fieldName = HeaderUtilities.RemoveQuotes(cd.Name).Value;
            if (string.IsNullOrEmpty(filename) && !string.Equals(fieldName, "file", StringComparison.OrdinalIgnoreCase))
                continue;
            var mediaType = string.IsNullOrWhiteSpace(section.ContentType) ? "application/octet-stream" : section.ContentType;
            return await files.PutAsync(scope, section.Body, mediaType, filename, ct).ConfigureAwait(false);
        }
        throw new FileStoreException(FileStoreErrorKind.InvalidRequest, "Multipart upload must contain a file part.");
    }

    private static async Task<(bool TooLarge, string Text)> ReadBoundedStreamTextAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8 * 1024];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxBytes - total + 1)), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return (true, "");
            ms.Write(buf, 0, read);
        }
        return (false, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }

    private static IResult MapError(HttpContext ctx, FileStoreException ex)
    {
        if (ex.Kind == FileStoreErrorKind.Unavailable)
            return StoreErrorHttp.UnavailableResult(ctx, 1, message: ex.Message);
        var refusal = Refusal(ex);
        return Results.Json(new { ok = false, code = refusal.Code, error = refusal.Error }, statusCode: refusal.Status);
    }

    private static IResult TooLarge(long maxBytes)
        => Results.Json(new { ok = false, code = "file_too_large", error = $"File exceeds max_bytes limit of {maxBytes} bytes." },
            statusCode: StatusCodes.Status413PayloadTooLarge);

    private static IngressRefusal Refusal(FileStoreException ex) => ex.Kind switch
    {
        FileStoreErrorKind.TooLarge => new(413, ex.Message, "file_too_large"),
        FileStoreErrorKind.UnsupportedMediaType => new(415, ex.Message, "unsupported_media_type"),
        FileStoreErrorKind.NotFound => new(404, ex.Message, "not_found"),
        FileStoreErrorKind.Unavailable => new(503, ex.Message, StoreErrorHttp.StoreUnavailableCode),
        _ => new(400, ex.Message, "invalid_file")
    };
}
