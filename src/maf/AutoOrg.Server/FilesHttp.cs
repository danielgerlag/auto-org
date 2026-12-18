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
    public const string DefaultRoute = "/v1/files";
    private const int MaxMultipartParts = 64;
    public static string OrgRoute(string orgId) => $"/v1/orgs/{Uri.EscapeDataString(orgId)}/files";

    public static void MapEndpoints(
        WebApplication app,
        IFileStore files,
        string scope,
        ServerSecurityPolicy security,
        string routePrefix = DefaultRoute)
    {
        app.MapPost(routePrefix, (HttpContext ctx, CancellationToken ct) =>
            HandleUploadAsync(ctx, files, scope, security, routePrefix, ct));

        app.MapGet($"{routePrefix}/{{fileId}}", (string fileId, HttpContext ctx, CancellationToken ct) =>
            HandleDownloadAsync(ctx, files, scope, fileId, security, ct));
    }

    public static async Task<IResult> HandleUploadAsync(
        HttpContext ctx,
        IFileStore files,
        string scope,
        ServerSecurityPolicy security,
        string routePrefix,
        CancellationToken ct)
    {
        if (!AuthorizeFileAccess(ctx, security))
            return Results.Json(new { ok = false, error = "Unauthorized." }, statusCode: 401);

        RaiseRequestBodyLimit(ctx, files.MaxBytes + 64 * 1024);

        try
        {
            OrgFile stored;
            if (IsMultipart(ctx.Request.ContentType, out var boundary))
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
            return MapError(ex);
        }
    }

    public static async Task<IResult> HandleDownloadAsync(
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
            return MapError(ex);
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
    public static async Task<(ParsedIngressBody? Body, IResult? Error)> TryReadIngressAsync(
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
                return (null, Results.Json(new { ok = false, error = $"Request body exceeds maximum size ({ServerSecurityPolicy.MaxIngressBodyBytes} bytes)." }, statusCode: 413));
            if (!ServerJsonHelpers.TryParseJsonObject(rawBody, out var obj, out var parseErr))
            {
                if (!security.VerifyIngress(ctx, rawBody, out var authErr))
                    return (null, Results.Json(new { ok = false, error = authErr }, statusCode: 401));
                return (null, Results.Json(new { ok = false, error = parseErr }, statusCode: 400));
            }
            var payload = ServerJsonHelpers.ConvertPayload(obj!["payload"]?.AsObject());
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
                    return (null, Results.Json(new { ok = false, error = $"Multipart request exceeds maximum of {MaxMultipartParts} parts." }, statusCode: 400));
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
                        return (null, Results.Json(new { ok = false, error = $"Envelope part exceeds maximum size ({ServerSecurityPolicy.MaxIngressBodyBytes} bytes)." }, statusCode: 413));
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
            return (null, MapError(ex));
        }
        catch (InvalidDataException ex)
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            return (null, Results.Json(new { ok = false, error = $"Malformed multipart request: {ex.Message}" }, statusCode: 400));
        }
        catch
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            throw;
        }

        rawEnvelope ??= "{}";
        var signedBody = SignedRoleTaskVerifier.ComputeMultipartSigningBody(rawEnvelope, attachmentManifest);
        if (!ServerJsonHelpers.TryParseJsonObject(rawEnvelope, out var envObj, out var envErr))
        {
            await CleanupAsync(files, scope, uploadedIds).ConfigureAwait(false);
            if (!security.VerifyIngress(ctx, signedBody, out var authErr))
                return (null, Results.Json(new { ok = false, error = authErr }, statusCode: 401));
            return (null, Results.Json(new { ok = false, error = envErr }, statusCode: 400));
        }

        var mergedPayload = ServerJsonHelpers.ConvertPayload(envObj!["payload"]?.AsObject());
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

    private static void RaiseRequestBodyLimit(HttpContext ctx, long limitBytes)
    {
        var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false } && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize < limitBytes))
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

    internal static IResult MapError(FileStoreException ex) => ex.Kind switch
    {
        FileStoreErrorKind.TooLarge => Results.Json(new { ok = false, code = "file_too_large", error = ex.Message }, statusCode: 413),
        FileStoreErrorKind.UnsupportedMediaType => Results.Json(new { ok = false, code = "unsupported_media_type", error = ex.Message }, statusCode: 415),
        FileStoreErrorKind.NotFound => Results.Json(new { ok = false, code = "not_found", error = ex.Message }, statusCode: 404),
        _ => Results.Json(new { ok = false, code = "invalid_file", error = ex.Message }, statusCode: 400)
    };
}
