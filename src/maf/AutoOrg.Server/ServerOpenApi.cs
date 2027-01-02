using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoOrg.Core;

namespace AutoOrg.Server;

/// <summary>
/// Generates spec-aware OpenAPI 3.1.0 documents and an interactive HTML reference page
/// for both Appliance mode (Fabric / Orleans) and Multi-Org Control-Plane mode (`--mode api`).
/// </summary>
public static class ServerOpenApi
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static string BuildApplianceJson(
        OrgSpec spec,
        OrgBundle bundle,
        AutoOrgServerOptions options,
        bool isOrleans = false,
        string? orgIdPrefix = null,
        bool inboxEnabled = false)
    {
        var doc = BuildApplianceDocument(spec, bundle, options, isOrleans, orgIdPrefix, inboxEnabled);
        return doc.ToJsonString(PrettyJson);
    }

    public static JsonObject BuildApplianceDocument(
        OrgSpec spec,
        OrgBundle bundle,
        AutoOrgServerOptions options,
        bool isOrleans = false,
        string? orgIdPrefix = null,
        bool inboxEnabled = false)
    {
        string prefix = string.IsNullOrEmpty(orgIdPrefix) ? "/v1" : $"/v1/orgs/{Uri.EscapeDataString(orgIdPrefix)}";
        string title = string.IsNullOrEmpty(orgIdPrefix)
            ? $"aorg-server — {spec.Name}"
            : $"aorg-server — {spec.Name} ({orgIdPrefix})";

        var schemas = BuildSharedSchemas();
        var enumMap = spec.Enums.ToDictionary(e => e.Name, e => e.Values, StringComparer.Ordinal);
        foreach (var msg in spec.Messages)
        {
            var msgSchema = BuildMessageSchema(msg, enumMap);
            schemas[$"Msg_{msg.Name}"] = msgSchema;
            schemas[$"IngressEnvelope_{msg.Name}"] = BuildTypedIngressEnvelopeSchema(msg.Name);
        }

        var paths = new JsonObject();

        // Health & Ring
        paths["/healthz"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Liveness and readiness probe",
                description: "Returns active org metadata, contract/law SHA-256 hashes, cluster mode, and pod identity.",
                tag: "Health & Cluster",
                responses: new JsonObject { ["200"] = JsonResp("Server health status", Ref("HealthResponse")) })
        };

        paths["/ring"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Live cluster membership ring",
                description: "Returns the active Rendezvous peer list or Orleans silo ring.",
                tag: "Health & Cluster",
                security: ReadAuthSecurity(),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("Membership ring", Ref("RingResponse")),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                })
        };

        // Spec-aware typed ingress routes for external world handlers
        var internalPrincipals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in spec.Actors) internalPrincipals.Add(a.Name);
        foreach (var ag in spec.Agents) internalPrincipals.Add(ag.Name);
        foreach (var r in spec.Roles) internalPrincipals.Add(r.Name);

        var roleTaskNames = spec.RoleTaskDecls.Select(rt => rt.Name).ToHashSet(StringComparer.Ordinal);
        var typedRoutes = new Dictionary<(string Target, string MsgType), HashSet<string>>();
        foreach (var actor in spec.Actors)
        {
            foreach (var h in actor.Handlers)
            {
                if (!string.Equals(h.HandlerKind, "message", StringComparison.Ordinal) || roleTaskNames.Contains(h.MsgType)) continue;
                var extSources = h.AllowedSources.Where(s => !internalPrincipals.Contains(s)).ToList();
                if (extSources.Count == 0 && h.AllowedSources.Count > 0) continue;
                var key = (actor.Name, h.MsgType);
                if (!typedRoutes.TryGetValue(key, out var senders))
                    typedRoutes[key] = senders = new HashSet<string>(StringComparer.Ordinal);
                foreach (var src in extSources.Count > 0 ? extSources : ["External"])
                    senders.Add(src);
            }
        }
        foreach (var agent in spec.Agents)
        {
            foreach (var msgType in agent.Receives)
            {
                if (roleTaskNames.Contains(msgType)) continue;
                var key = (agent.Name, msgType);
                if (!typedRoutes.TryGetValue(key, out var senders))
                    typedRoutes[key] = senders = new HashSet<string>(StringComparer.Ordinal);
                senders.Add("External");
            }
        }

        var msgMap = spec.Messages.ToDictionary(m => m.Name, StringComparer.Ordinal);
        foreach (var ((target, msgType), senders) in typedRoutes.OrderBy(kv => kv.Key.Target).ThenBy(kv => kv.Key.MsgType))
        {
            string route = $"{prefix}/ingress/{target}/{msgType}";
            string senderHint = string.Join(", ", senders.OrderBy(s => s));
            bool hasTyped = schemas.ContainsKey($"IngressEnvelope_{msgType}");
            var reqBody = JsonBody(hasTyped ? Ref($"IngressEnvelope_{msgType}") : Ref("IngressEnvelope"), required: true);
            if (msgMap.TryGetValue(msgType, out var mdecl) && OrgFile.HasFileFields(mdecl))
            {
                var mpProps = new JsonObject { ["envelope"] = StrProp("JSON IngressEnvelope string (capped at 1 MiB)") };
                foreach (var f in mdecl.Fields.Where(f => OrgFile.ContainsFileType(f.TypeName)))
                {
                    mpProps[f.Name] = OrgFile.IsFileListType(f.TypeName)
                        ? new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["format"] = "binary" } }
                        : new JsonObject { ["type"] = "string", ["format"] = "binary" };
                }
                reqBody["content"]!.AsObject()["multipart/form-data"] = new JsonObject
                {
                    ["schema"] = new JsonObject { ["type"] = "object", ["properties"] = mpProps }
                };
            }
            paths[route] = new JsonObject
            {
                ["post"] = Op(
                    summary: $"Submit {msgType} to {target}",
                    description: $"External ingress for `{msgType}` targeting `{target}`. Declared external sender(s): {senderHint}. " +
                                 "Enforces 1 MiB envelope limit (413), HMAC signature when configured (401), and internal principal/timer anti-spoofing (403).",
                    tag: "Ingress (Spec-Typed)",
                    security: IngressAuthSecurity(),
                    parameters: inboxEnabled ? MergeParams(IngressHeaderParameters(), PreferParam()) : IngressHeaderParameters(),
                    requestBody: reqBody,
                    responses: IngressResponses(inbox: inboxEnabled, isOrleans: isOrleans))
            };
        }

        // Generic ingress route
        paths[$"{prefix}/ingress/{{target}}/{{msgType}}"] = new JsonObject
        {
            ["post"] = Op(
                summary: "Submit an external message envelope",
                description: "Generic external ingress endpoint. Accepts optional `X-Sender`, `X-Correlation-Id`, and `X-Idempotency-Key` / `Idempotency-Key` header fallbacks when omitted from the JSON body. " +
                             "Rejects bodies > 1 MiB (413), spoofed internal actors/agents/roles/timers or declared `task` responses (403), and contract/ACL/`ensures` violations (422).",
                tag: "Ingress",
                security: IngressAuthSecurity(),
                parameters: MergeParams(
                    PathParam("target", "Target actor or agent name declared in the .aorg spec"),
                    PathParam("msgType", "Message type declared in the .aorg spec"),
                    IngressHeaderParameters(),
                    inboxEnabled ? PreferParam() : new JsonArray()),
                requestBody: JsonBody(Ref("IngressEnvelope"), required: true),
                responses: IngressResponses(inbox: inboxEnabled, isOrleans: isOrleans))
        };

        if (inboxEnabled)
            AddInboxPaths(paths, prefix);

        // Files endpoints (claim-check upload/download for .aorg `File` fields)
        paths[$"{prefix}/files"] = new JsonObject
        {
            ["post"] = Op(
                summary: "Upload a file attachment",
                description: "Streams a binary or multipart file into the organization's `[files]` store and returns an immutable `OrgFile` descriptor for use in `File` message fields.",
                tag: "Files",
                security: ReadAuthSecurity(),
                requestBody: new JsonObject
                {
                    ["required"] = true,
                    ["content"] = new JsonObject
                    {
                        ["multipart/form-data"] = new JsonObject
                        {
                            ["schema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["file"] = new JsonObject { ["type"] = "string", ["format"] = "binary" }
                                },
                                ["required"] = new JsonArray("file")
                            }
                        },
                        ["application/octet-stream"] = new JsonObject
                        {
                            ["schema"] = new JsonObject { ["type"] = "string", ["format"] = "binary" }
                        }
                    }
                },
                responses: new JsonObject
                {
                    ["201"] = JsonResp("Stored file descriptor", Ref("OrgFile")),
                    ["400"] = JsonResp("Invalid file request", Ref("ErrorResponse")),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                    ["413"] = JsonResp("File exceeds [files].max_bytes", Ref("ErrorResponse")),
                    ["415"] = JsonResp("Media type rejected by [files].allowed_media_types", Ref("ErrorResponse"))
                })
        };

        paths[$"{prefix}/files/{{fileId}}"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Download a stored file attachment",
                description: "Streams the raw bytes of a stored `File` descriptor returned by ingress, `externalOutputs`, or `role-tasks/pending`.",
                tag: "Files",
                security: ReadAuthSecurity(),
                parameters: new JsonArray(PathParam("fileId", "Stored file identifier (`OrgFile.id`)")),
                responses: new JsonObject
                {
                    ["200"] = new JsonObject
                    {
                        ["description"] = "Raw file stream",
                        ["content"] = new JsonObject
                        {
                            ["application/octet-stream"] = new JsonObject
                            {
                                ["schema"] = new JsonObject { ["type"] = "string", ["format"] = "binary" }
                            }
                        }
                    },
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                    ["404"] = JsonResp("File not found", Ref("ErrorResponse"))
                })
        };

        if (string.Equals(options.ClusterMode, "rendezvous", StringComparison.OrdinalIgnoreCase))
        {
            string deliverRoute = string.IsNullOrEmpty(orgIdPrefix)
                ? "/internal/deliver"
                : $"/internal/orgs/{Uri.EscapeDataString(orgIdPrefix)}/deliver";
            paths[deliverRoute] = new JsonObject
            {
                ["post"] = Op(
                    summary: "Internal Rendezvous peer forwarding",
                    description: "Mounted only with `--cluster rendezvous`. Authenticated via `X-AutoOrg-Cluster-Secret` when `--cluster-secret` / `AORG_CLUSTER_SECRET` is configured. Admin port only when `--admin-port` is set.",
                    tag: "Health & Cluster",
                    security: ClusterSecretSecurity(),
                    requestBody: JsonBody(Ref("InternalDeliverRequest"), required: true),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Forwarded envelope executed", Obj(
                            ("ok", BoolProp()), ("executedPod", StrProp()), ("executedPodName", StrProp()))),
                        ["400"] = JsonResp("Malformed envelope", Ref("ErrorResponse")),
                        ["401"] = JsonResp("Invalid or missing X-AutoOrg-Cluster-Secret", Ref("ErrorResponse"))
                    })
            };
        }

        // State endpoints
        if (!isOrleans)
        {
            paths[$"{prefix}/state"] = new JsonObject
            {
                ["get"] = Op(
                    summary: "List all in-memory actor states",
                    description: "Returns a map of actor name -> entity key -> current state fields.",
                    tag: "State & Observability",
                    security: ReadAuthSecurity(),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("All actor states", new JsonObject { ["type"] = "object", ["additionalProperties"] = true }),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                    })
            };
        }

        paths[$"{prefix}/state/{{actor}}/{{key}}"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Inspect a single actor instance's state",
                description: "Loads fresh persisted state on distributed stores or Microsoft Orleans grains.",
                tag: "State & Observability",
                security: ReadAuthSecurity(),
                parameters: new JsonArray(
                    PathParam("actor", "Actor name declared in the .aorg spec"),
                    PathParam("key", "Actor entity key (use `__singleton__` for singleton actors)")),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("Actor instance state", Obj(
                        ("actor", StrProp()), ("key", StrProp()),
                        ("fields", new JsonObject { ["type"] = "object", ["additionalProperties"] = true }))),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                    ["404"] = JsonResp("Unknown actor or no state for key", Ref("ErrorResponse"))
                })
        };

        // Memory endpoints
        paths[$"{prefix}/memories/{{storeName}}"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Inspect canonical and quarantined memory entries",
                description: "Returns committed canonical entries and pending `propose`-staged entries awaiting curation.",
                tag: "Memory & Curation",
                security: ReadAuthSecurity(),
                parameters: new JsonArray(PathParam("storeName", "Memory store name declared in the .aorg spec")),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("Memory snapshot", Obj(
                        ("storeName", StrProp()),
                        ("canonical", new JsonObject { ["type"] = "array", ["items"] = new JsonObject() }),
                        ("conditionalCuration", BoolProp("Present and true only when atomic expectedProposal checks are supported")),
                        ("staged", new JsonObject { ["type"] = "array", ["items"] = new JsonObject() }))),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                    ["404"] = JsonResp("Unknown memory store", Ref("ErrorResponse"))
                })
        };

        paths[$"{prefix}/memories/{{storeName}}/curate"] = new JsonObject
        {
            ["post"] = Op(
                summary: "Promote or discard quarantined memory proposals",
                description: "Promotes or discards a specific staged entry (`index`) or all staged entries in the store.",
                tag: "Memory & Curation",
                security: WriteAuthSecurity(),
                parameters: new JsonArray(PathParam("storeName", "Memory store name")),
                requestBody: JsonBody(Ref("CurateRequest"), required: true),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("Curation applied", Ref("CurateResponse")),
                    ["400"] = JsonResp("Invalid request body or conditional index", Ref("ErrorResponse")),
                    ["409"] = JsonResp("Proposal changed or conditional curation is unsupported", Ref("ErrorResponse")),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                    ["404"] = JsonResp("Unknown memory store", Ref("ErrorResponse"))
                })
        };

        {
            paths[$"{prefix}/role-tasks/pending"] = new JsonObject
            {
                ["get"] = Op(
                    summary: "List pending role tasks",
                    description: "Lists parked role tasks waiting on a role principal response.",
                    tag: "Role Tasks",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(InboxParameter("limit", 100), InboxParameter("offset", 0)),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Pending role tasks", new JsonObject { ["type"] = "object", ["additionalProperties"] = true }),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                    })
            };

            paths[$"{prefix}/role-tasks/{{taskId}}/respond"] = new JsonObject
            {
                ["post"] = Op(
                    summary: "Submit a typed response to a parked role task",
                    description: "Validates `response` against the declared task or approval schema and requires one configured credential before resuming the actor turn. `role_task_hmac_secret` requires `signatureHex`. An OIDC issuer or `jwt_hmac_secret` requires a verified bearer token for the task's role. When neither is configured, `admin_api_key` is required. With none set, localhost binds are allowed.",
                    tag: "Role Tasks",
                    security: RoleTaskAuthSecurity(),
                    parameters: new JsonArray(PathParam("taskId", "Pending role task ID")),
                    requestBody: JsonBody(Ref("RoleTaskResponseRequest"), required: true),
                    responses: RoleTaskResponses())
            };
        }

        if (!isOrleans)
        {
            paths[$"{prefix}/role-tasks/callback"] = new JsonObject
            {
                ["post"] = Op(
                    summary: "Signed webhook role task callback",
                    description: "Receives an out-of-band role task response for the task named by `taskId`. The body must carry a valid `autoorg.role_task.v1` HMAC signature.",
                    tag: "Role Tasks",
                    security: RoleTaskAuthSecurity(),
                    requestBody: JsonBody(Ref("RoleTaskResponseRequest"), required: true),
                    responses: RoleTaskResponses())
            };

            paths[$"{prefix}/flights"] = new JsonObject
            {
                ["get"] = Op(
                    summary: "Inspect flight log",
                    description: "Returns recorded turn execution events, judge evaluations, tool calls, and decisions.",
                    tag: "State & Observability",
                    security: ReadAuthSecurity(),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Flight log entries", new JsonObject { ["type"] = "array", ["items"] = new JsonObject() }),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                    })
            };
        }

        string openApiRoute = string.IsNullOrEmpty(orgIdPrefix) ? "/openapi.json" : $"{prefix}/openapi.json";
        paths[openApiRoute] = new JsonObject
        {
            ["get"] = Op(
                summary: "OpenAPI 3.1.0 specification",
                description: "Returns this spec-aware OpenAPI 3.1.0 JSON document including typed schemas for all `.aorg` messages.",
                tag: "Documentation",
                security: ReadAuthSecurity(),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("OpenAPI 3.1.0 JSON", new JsonObject { ["type"] = "object" }),
                    ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                })
        };

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = title,
                ["version"] = spec.Version,
                ["description"] =
                    $"Auto-generated OpenAPI 3.1.0 specification for `{spec.Name}` hosted on `aorg-server` v{AutoOrgServerOptions.ServerVersion}.\n\n" +
                    $"- **Contract SHA-256:** `{bundle.ContractSha256}`\n" +
                    $"- **Law SHA-256:** `{bundle.LawSha256}`\n" +
                    $"- **Mode:** `{options.Mode}` (`cluster={options.ClusterMode}`)"
            },
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = BuildSecuritySchemes(),
                ["schemas"] = schemas
            }
        };
    }

    public static string BuildControlPlaneJson(AutoOrgServerOptions options, IReadOnlyList<OrgDeploymentRecord> orgs)
    {
        var doc = BuildControlPlaneDocument(options, orgs);
        return doc.ToJsonString(PrettyJson);
    }

    public static JsonObject BuildControlPlaneDocument(AutoOrgServerOptions options, IReadOnlyList<OrgDeploymentRecord> orgs)
    {
        var schemas = BuildSharedSchemas();
        schemas["DeployOrgRequest"] = Obj(
            ("aorgSource", StrProp("Raw `.aorg` source code (supply either `aorgSource` or `bundleJson`)")),
            ("bundleJson", StrProp("Sealed `.orgir.json` OrgBundle JSON string (supply either `bundleJson` or `aorgSource`)")),
            ("bindingsToml", StrProp("Optional per-org TOML bindings. When set, they replace the server base bindings for this org")));
        schemas["UpgradeOrgRequest"] = Obj(
            ("aorgSource", StrProp("Candidate `.aorg` source code")),
            ("bundleJson", StrProp("Candidate sealed `.orgir.json` OrgBundle JSON")),
            ("bindingsToml", StrProp("Optional updated TOML bindings")),
            ("policy", new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("migrate_in_place", "drain_in_flight"),
                ["default"] = "migrate_in_place",
                ["description"] = "Zero-downtime state upgrade strategy"
            }));
        schemas["OrgSummary"] = Obj(
            ("orgId", StrProp()), ("generation", IntProp()), ("status", StrProp("active | paused")),
            ("orgName", StrProp()), ("orgVersion", StrProp()),
            ("contractSha256", StrProp()), ("lawSha256", StrProp()), ("updatedAt", StrProp()));
        schemas["DiffOrgResponse"] = Obj(
            ("orgId", StrProp()), ("currentVersion", StrProp()), ("candidateVersion", StrProp()),
            ("currentContractSha256", StrProp()), ("candidateContractSha256", StrProp()),
            ("currentLawSha256", StrProp()), ("candidateLawSha256", StrProp()),
            ("classification", StrProp("NO_SEMANTIC_CHANGE | HOT_SWAP_SAFE | MIGRATION_SAFE | REDEPLOY_REQUIRED")),
            ("canHotSwap", BoolProp()), ("detail", StrProp()));

        var paths = new JsonObject
        {
            ["/healthz"] = new JsonObject
            {
                ["get"] = Op("Liveness and readiness probe", "Returns control-plane health, registry backend, and mounted org count.", "Health & Cluster",
                    responses: new JsonObject { ["200"] = JsonResp("Health status", new JsonObject { ["type"] = "object" }) })
            },
            ["/ring"] = new JsonObject
            {
                ["get"] = Op("Cluster membership ring", "Returns live Rendezvous peer nodes.", "Health & Cluster",
                    security: ReadAuthSecurity(),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Ring state", Ref("RingResponse")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs"] = new JsonObject
            {
                ["get"] = Op("List deployed organizations", "Lists all orgs registered in the control-plane registry.", "Control Plane",
                    security: ReadAuthSecurity(),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Registered orgs", Obj(("orgs", new JsonObject { ["type"] = "array", ["items"] = Ref("OrgSummary") }))),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}"] = new JsonObject
            {
                ["get"] = Op("Get organization details & deployment history", "Returns current org metadata and generation history.", "Control Plane",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID (`[A-Za-z0-9][A-Za-z0-9_-]{0,63}`)")),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org record with history", Ref("OrgSummary")),
                        ["400"] = JsonResp("Invalid orgId", Ref("ErrorResponse")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse"))
                    }),
                ["delete"] = Op("Delete and unmount organization", "Removes an org from the registry and unmounts it across peers.", "Control Plane",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org deleted", Obj(("ok", BoolProp()), ("deleted", StrProp()))),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/deploy"] = new JsonObject
            {
                ["post"] = Op("Deploy or replace an organization", "Compiles+verifies `.aorg` source or validates a sealed `.orgir.json` bundle and mounts it with `{orgId}::` tenant isolation.", "Control Plane",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    requestBody: JsonBody(Ref("DeployOrgRequest"), required: true),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org deployed", Ref("OrgSummary")),
                        ["400"] = JsonResp("Invalid request or orgId", Ref("ErrorResponse")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["422"] = JsonResp("Verification, integrity, or bindings validation error", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/diff"] = new JsonObject
            {
                ["post"] = Op("Classify candidate upgrade compatibility", "Diffs a candidate `.aorg` or bundle against the active org (`NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, or `REDEPLOY_REQUIRED`).", "Control Plane",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    requestBody: JsonBody(Ref("DeployOrgRequest"), required: true),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Upgrade classification", Ref("DiffOrgResponse")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse")),
                        ["422"] = JsonResp("Parse/verification error", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/upgrade"] = new JsonObject
            {
                ["post"] = Op("Zero-downtime live org upgrade", "Upgrades an org (`migrate_in_place` or `drain_in_flight`), increments `generation`, and notifies cluster peers.", "Control Plane",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    requestBody: JsonBody(Ref("UpgradeOrgRequest"), required: true),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org upgraded", Ref("OrgSummary")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse")),
                        ["409"] = JsonResp("Incompatible upgrade rejected", Ref("ErrorResponse")),
                        ["422"] = JsonResp("Verification or bindings error", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/pause"] = new JsonObject
            {
                ["post"] = Op("Pause organization ingress", "Marks the org paused so public ingress returns `503 Service Unavailable`.", "Control Plane",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org paused", Obj(("ok", BoolProp()), ("orgId", StrProp()), ("generation", IntProp()), ("status", StrProp()))),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/resume"] = new JsonObject
            {
                ["post"] = Op("Resume organization ingress", "Restores a paused org to `active` status across the cluster.", "Control Plane",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Org resumed", Obj(("ok", BoolProp()), ("orgId", StrProp()), ("generation", IntProp()), ("status", StrProp()))),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Org not found", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/ingress/{target}/{msgType}"] = new JsonObject
            {
                ["post"] = Op("Submit external message to a deployed org", "Per-org data-plane ingress with version fencing, 1 MiB body limit (413), HMAC auth (401), anti-spoofing (403), and paused check (503).", "Data Plane",
                    security: IngressAuthSecurity(),
                    parameters: MergeParams(
                        PathParam("orgId", "Tenant organization ID"),
                        PathParam("target", "Target actor or agent name"),
                        PathParam("msgType", "Message type name"),
                        IngressHeaderParameters()),
                    requestBody: JsonBody(Ref("IngressEnvelope"), required: true),
                    responses: IngressResponses(includePaused: true))
            },
            ["/v1/orgs/{orgId}/state"] = new JsonObject
            {
                ["get"] = Op("List org actor states", "Returns all namespaced actor states for the org.", "State & Observability",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject { ["200"] = JsonResp("Actor states", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Org not found", Ref("ErrorResponse")) })
            },
            ["/v1/orgs/{orgId}/state/{actor}/{key}"] = new JsonObject
            {
                ["get"] = Op("Inspect org actor instance state", "Returns persisted state for a specific actor key inside `{orgId}`.", "State & Observability",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID"), PathParam("actor", "Actor name"), PathParam("key", "Entity key")),
                    responses: new JsonObject { ["200"] = JsonResp("Actor state", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Not found", Ref("ErrorResponse")) })
            },
            ["/v1/orgs/{orgId}/memories/{storeName}"] = new JsonObject
            {
                ["get"] = Op("Inspect org memory store", "Returns canonical and quarantined staged entries. Only stores with conditionalCuration: true support atomic expectedProposal checks.", "Memory & Curation",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID"), PathParam("storeName", "Memory store name")),
                    responses: new JsonObject { ["200"] = JsonResp("Memory entries", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Not found", Ref("ErrorResponse")) })
            },
            ["/v1/orgs/{orgId}/memories/{storeName}/curate"] = new JsonObject
            {
                ["post"] = Op("Curate org memory proposals", "Promotes or discards staged memory entries.", "Memory & Curation",
                    security: WriteAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID"), PathParam("storeName", "Memory store name")),
                    requestBody: JsonBody(Ref("CurateRequest"), required: true),
                    responses: new JsonObject
                    {
                        ["200"] = JsonResp("Curation applied", Ref("CurateResponse")),
                        ["400"] = JsonResp("Invalid request body or conditional index", Ref("ErrorResponse")),
                        ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                        ["404"] = JsonResp("Not found", Ref("ErrorResponse")),
                        ["409"] = JsonResp("Proposal changed or conditional curation is unsupported", Ref("ErrorResponse"))
                    })
            },
            ["/v1/orgs/{orgId}/flights"] = new JsonObject
            {
                ["get"] = Op("Inspect org flight log", "Returns recorded execution events for the org.", "State & Observability",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject { ["200"] = JsonResp("Flight log", new JsonObject { ["type"] = "array", ["items"] = new JsonObject() }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Not found", Ref("ErrorResponse")) })
            },
            ["/v1/role-tasks/pending"] = new JsonObject
            {
                ["get"] = Op("Aggregated cross-org role task inbox", "Lists pending role tasks across all mounted organizations.", "Role Tasks",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(InboxParameter("limit", 100), InboxParameter("offset", 0)),
                    responses: new JsonObject { ["200"] = JsonResp("Aggregated pending role tasks", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["429"] = BackpressureResp() })
            },
            ["/v1/orgs/{orgId}/role-tasks/pending"] = new JsonObject
            {
                ["get"] = Op("List pending role tasks for one org", "Lists parked role tasks for `{orgId}`.", "Role Tasks",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID"), InboxParameter("limit", 100), InboxParameter("offset", 0)),
                    responses: new JsonObject { ["200"] = JsonResp("Pending role tasks", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Not found", Ref("ErrorResponse")) })
            },
            ["/v1/orgs/{orgId}/role-tasks/{taskId}/respond"] = new JsonObject
            {
                ["post"] = Op("Respond to org role task", "Submit a validated response to a parked role task.", "Role Tasks",
                    security: RoleTaskAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID"), PathParam("taskId", "Pending role task ID")),
                    requestBody: JsonBody(Ref("RoleTaskResponseRequest"), required: true),
                    responses: RoleTaskResponses())
            },
            ["/v1/orgs/{orgId}/role-tasks/callback"] = new JsonObject
            {
                ["post"] = Op("Signed webhook role task callback for org", "Receives a signed role task response callback.", "Role Tasks",
                    security: RoleTaskAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    requestBody: JsonBody(Ref("RoleTaskResponseRequest"), required: true),
                    responses: RoleTaskResponses())
            },
            ["/v1/orgs/{orgId}/openapi.json"] = new JsonObject
            {
                ["get"] = Op("Spec-aware OpenAPI 3.1.0 for a single deployed org", "Generates typed `.aorg` message schemas and ingress endpoints for `{orgId}`.", "Documentation",
                    security: ReadAuthSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    responses: new JsonObject { ["200"] = JsonResp("Per-org OpenAPI 3.1.0 JSON", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["404"] = JsonResp("Not found", Ref("ErrorResponse")) })
            },
            ["/openapi.json"] = new JsonObject
            {
                ["get"] = Op("Control-plane OpenAPI 3.1.0 specification", "Returns the multi-org control-plane OpenAPI 3.1.0 JSON document.", "Documentation",
                    security: ReadAuthSecurity(),
                    responses: new JsonObject { ["200"] = JsonResp("OpenAPI 3.1.0 JSON", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["429"] = BackpressureResp() })
            }
        };

        if (string.Equals(options.ClusterMode, "rendezvous", StringComparison.OrdinalIgnoreCase))
        {
            paths["/internal/orgs/{orgId}/deliver"] = new JsonObject
            {
                ["post"] = Op("Internal per-org Rendezvous peer forwarding", "Mounted with `--cluster rendezvous`. Authenticated via `X-AutoOrg-Cluster-Secret`.", "Health & Cluster",
                    security: ClusterSecretSecurity(),
                    parameters: new JsonArray(PathParam("orgId", "Tenant organization ID")),
                    requestBody: JsonBody(Ref("InternalDeliverRequest"), required: true),
                    responses: new JsonObject { ["200"] = JsonResp("Executed", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")), ["429"] = BackpressureResp() })
            };
        }

        string orgSummary = orgs.Count == 0
            ? "No organizations currently mounted — deploy one via `POST /v1/orgs/{orgId}/deploy`."
            : "Mounted orgs: " + string.Join(", ", orgs.Select(o => $"`{o.OrgId}` (`GET /v1/orgs/{o.OrgId}/openapi.json`)"));

        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject
            {
                ["title"] = "aorg-server — Multi-Org Control Plane",
                ["version"] = AutoOrgServerOptions.ServerVersion,
                ["description"] =
                    $"OpenAPI 3.1.0 specification for `aorg-server --mode api` (`cluster={options.ClusterMode}`).\n\n{orgSummary}"
            },
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["securitySchemes"] = BuildSecuritySchemes(),
                ["schemas"] = schemas
            }
        };
    }

    public static string BuildDocsHtml(string title, string specUrl)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeSpecUrl = WebUtility.HtmlEncode(specUrl);
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{safeTitle}} — API Docs</title>
              <style>
                :root { color-scheme: dark; }
                body { margin: 0; font-family: ui-sans-serif, system-ui, -apple-system, sans-serif; background: #0b1120; color: #e2e8f0; }
                #fallback { max-width: 980px; margin: 0 auto; padding: 28px 20px 64px; display: none; }
                .hdr { display: flex; justify-content: space-between; align-items: baseline; gap: 12px; border-bottom: 1px solid #1e293b; padding-bottom: 14px; margin-bottom: 20px; }
                .hdr h1 { margin: 0; font-size: 1.4rem; color: #38bdf8; }
                .hdr a { color: #94a3b8; font-size: 0.9rem; }
                .ep { border: 1px solid #1e293b; background: #111827; border-radius: 8px; padding: 12px 14px; margin-bottom: 10px; }
                .m { display: inline-block; font-weight: 700; font-size: 0.78rem; padding: 2px 8px; border-radius: 4px; margin-right: 8px; text-transform: uppercase; }
                .m-get { background: #0c4a6e; color: #7dd3fc; }
                .m-post { background: #14532d; color: #86efac; }
                .m-delete { background: #7f1d1d; color: #fca5a5; }
                .p { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 0.92rem; color: #f8fafc; }
                .s { color: #94a3b8; font-size: 0.88rem; margin-top: 6px; }
              </style>
            </head>
            <body>
              <script id="api-reference" data-url="{{safeSpecUrl}}"></script>
              <div id="fallback">
                <div class="hdr">
                  <h1>{{safeTitle}}</h1>
                  <a href="{{safeSpecUrl}}">Download OpenAPI 3.1 JSON</a>
                </div>
                <div id="fallback-body">Loading {{safeSpecUrl}}...</div>
              </div>
              <script>
                async function renderFallback() {
                  const box = document.getElementById('fallback');
                  const body = document.getElementById('fallback-body');
                  box.style.display = 'block';
                  try {
                    const res = await fetch('{{safeSpecUrl}}');
                    const doc = await res.json();
                    const items = [];
                    for (const [path, ops] of Object.entries(doc.paths || {})) {
                      for (const [method, op] of Object.entries(ops)) {
                        const row = document.createElement('div');
                        row.className = 'ep';
                        for (const [tag, cls, text] of [['span', 'm m-' + method, method], ['span', 'p', path], ['div', 's', op.summary || '']]) {
                          const field = document.createElement(tag);
                          field.className = cls;
                          field.textContent = text;
                          row.append(field);
                        }
                        items.push(row);
                      }
                    }
                    body.replaceChildren(...items);
                    if (!items.length) body.textContent = 'No paths found.';
                  } catch (e) {
                    body.textContent = 'Failed to load OpenAPI spec: ' + e;
                  }
                }
              </script>
              <script src="https://cdn.jsdelivr.net/npm/@scalar/api-reference" onerror="renderFallback()"></script>
            </body>
            </html>
            """;
    }

    internal static JsonObject BuildMessageSchema(MsgDecl msg, IReadOnlyDictionary<string, IReadOnlyList<string>> enums)
    {
        var props = new JsonObject();
        var req = new JsonArray();
        foreach (var f in msg.Fields)
        {
            var (schema, nullable) = MapAorgTypeToJsonSchema(f.TypeName, enums);
            props[f.Name] = schema;
            if (!nullable) req.Add(f.Name);
        }
        var obj = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["additionalProperties"] = false
        };
        if (req.Count > 0) obj["required"] = req;
        return obj;
    }

    private static (JsonObject Schema, bool Nullable) MapAorgTypeToJsonSchema(string rawType, IReadOnlyDictionary<string, IReadOnlyList<string>> enums)
    {
        var t = rawType.Trim();
        bool nullable = t.EndsWith('?');
        if (nullable) t = t[..^1].Trim();
        if (t.StartsWith("Option<", StringComparison.Ordinal) && t.EndsWith('>'))
        {
            nullable = true;
            t = t[7..^1].Trim();
        }

        JsonObject schema;
        if (t == "File")
            schema = nullable ? new JsonObject { ["oneOf"] = new JsonArray(Ref("OrgFile"), new JsonObject { ["type"] = "null" }) } : Ref("OrgFile");
        else if (t is "Int" or "Int64")
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("integer", "null") : "integer" };
        else if (t is "Float" or "Double" or "Decimal")
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("number", "null") : "number" };
        else if (t == "Bool")
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("boolean", "null") : "boolean" };
        else if (t.StartsWith("List<", StringComparison.Ordinal) && t.EndsWith('>'))
        {
            var (inner, _) = MapAorgTypeToJsonSchema(t[5..^1], enums);
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("array", "null") : "array", ["items"] = inner };
        }
        else if (t.StartsWith("Set<", StringComparison.Ordinal) && t.EndsWith('>'))
        {
            var (inner, _) = MapAorgTypeToJsonSchema(t[4..^1], enums);
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("array", "null") : "array", ["items"] = inner, ["uniqueItems"] = true };
        }
        else if (t.StartsWith("Map<", StringComparison.Ordinal) && t.EndsWith('>'))
        {
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("object", "null") : "object", ["additionalProperties"] = true };
        }
        else if (enums.TryGetValue(t, out var values))
        {
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(v);
            if (nullable) arr.Add(null);
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("string", "null") : "string", ["enum"] = arr };
        }
        else
        {
            schema = new JsonObject { ["type"] = nullable ? new JsonArray("string", "null") : "string" };
            if (t == "Timestamp") schema["format"] = "date-time";
        }
        return (schema, nullable);
    }

    private static JsonObject BuildTypedIngressEnvelopeSchema(string msgName) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["correlationId"] = StrProp("Workflow/entity correlation ID (falls back to `X-Correlation-Id` header or auto-generated)"),
            ["sender"] = StrProp("External world sender principal (falls back to `X-Sender` header or `External`)"),
            ["envelopeId"] = StrProp("Idempotent envelope ID (falls back to `X-Idempotency-Key` / `Idempotency-Key` header or auto-generated)"),
            ["payload"] = Ref($"Msg_{msgName}")
        },
        ["required"] = new JsonArray("payload")
    };

    private static JsonObject BuildSecuritySchemes() => new()
    {
        ["BearerAuth"] = new JsonObject
        {
            ["type"] = "http",
            ["scheme"] = "bearer",
            ["bearerFormat"] = "JWT or Admin API Key",
            ["description"] = "OIDC/Entra ID JWT (`[server].oidc_authority`), HS256 JWT (`jwt_hmac_secret`), or `admin_api_key`."
        },
        ["ApiKeyAuth"] = new JsonObject
        {
            ["type"] = "apiKey",
            ["in"] = "header",
            ["name"] = "X-AutoOrg-Api-Key",
            ["description"] = "Static admin API key configured in `[server].admin_api_key`."
        },
        ["HmacSignature"] = new JsonObject
        {
            ["type"] = "apiKey",
            ["in"] = "header",
            ["name"] = "X-AutoOrg-Signature",
            ["description"] = "Timestamped HMAC-SHA256 signature (`sha256=<hex>`) over method, path, sender, correlation id, idempotency key, `X-AutoOrg-Timestamp`, and body, signed with `[server].ingress_hmac_secret`."
        },
        ["ClusterSecret"] = new JsonObject
        {
            ["type"] = "apiKey",
            ["in"] = "header",
            ["name"] = "X-AutoOrg-Cluster-Secret",
            ["description"] = "Shared secret for internal Rendezvous peer forwarding (`--cluster-secret` / `AORG_CLUSTER_SECRET`)."
        }
    };

    /// <summary>A copy of a schema that stands by itself, outside the document that has the shared ones.</summary>
    internal static JsonNode? Standalone(JsonNode? schema) => schema switch
    {
        JsonObject o when o["$ref"] is JsonValue r && r.GetValue<string>() == FileRef => FileSchema(),
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Standalone(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Standalone)]),
        _ => schema?.DeepClone()
    };

    private const string FileRef = "#/components/schemas/OrgFile";

    private static JsonObject FileSchema() => Obj(
        ("id", StrProp("Unique file store identifier")),
        ("sha256", StrProp("Lowercase hex SHA-256 content digest")),
        ("media_type", StrProp("MIME type (e.g. `application/pdf`, `image/png`, `text/plain`)")),
        ("filename", StrProp("Sanitized display filename")),
        ("size_bytes", IntProp("File size in bytes")));

    private static JsonObject BuildSharedSchemas() => new()
    {
        ["OrgFile"] = FileSchema(),
        ["ErrorResponse"] = Obj(("ok", BoolProp()), ("error", StrProp())),
        ["BackpressureResponse"] = Obj(
            ("ok", BoolProp()),
            ("code", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("ingress_saturated", "key_saturated", "lane_full", "scope_full", "idempotency_conflict", "inbox_unavailable", "shutting_down") }),
            ("error", StrProp()), ("correlationId", StrProp())),
        ["IngressAcceptedResponse"] = Obj(
            ("ok", BoolProp()), ("accepted", BoolProp()), ("receiptId", StrProp("Capability for `GET /v1/inbox/{receiptId}`")),
            ("status", StrProp()), ("correlationId", StrProp()), ("envelopeId", StrProp()),
            ("lanePosition", IntProp("0 = next to run in its lane"))),
        ["InboxReceipt"] = Obj(
            ("receiptId", StrProp()), ("status", StrProp("queued | leased | handed_off | completed | failed | dead | cancelled")),
            ("outcome", StrProp("committed | duplicate_ignored | guard_blocked | stashed | agent_completed | stateless_completed | acl_denied | contract_violation | ensures_violation | budget_exceeded | target_removed | internal_error")),
            ("correlationId", StrProp()), ("envelopeId", StrProp()), ("target", StrProp()), ("msgType", StrProp()),
            ("attempts", IntProp()), ("admittedAt", StrProp()), ("handedOffAt", StrProp()), ("completedAt", StrProp()),
            ("lastError", StrProp()), ("lanePosition", IntProp()),
            ("externalOutputs", new JsonObject { ["type"] = "array", ["items"] = Ref("ExternalOutput") }),
            ("outputsComplete", BoolProp("false when a sweep finished the entry after a crash"))),
        ["HealthResponse"] = Obj(
            ("ok", BoolProp()), ("mode", StrProp()), ("cluster", StrProp()),
            ("org", StrProp()), ("version", StrProp()),
            ("contractSha256", StrProp()), ("lawSha256", StrProp()),
            ("podIp", StrProp()), ("podName", StrProp())),
        ["RingResponse"] = Obj(
            ("cluster", StrProp()), ("self", StrProp()), ("podName", StrProp()),
            ("peers", new JsonObject { ["type"] = "array", ["items"] = StrProp() })),
        ["IngressEnvelope"] = Obj(
            ("correlationId", StrProp("Correlation ID (optional; falls back to `X-Correlation-Id`)")),
            ("sender", StrProp("External sender principal (optional; falls back to `X-Sender` or `External`)")),
            ("envelopeId", StrProp("Idempotency envelope ID (optional; falls back to `X-Idempotency-Key` / `Idempotency-Key`)")),
            ("payload", new JsonObject { ["type"] = "object", ["additionalProperties"] = true, ["description"] = "Message fields declared in the `.aorg` `msg` definition" })),
        ["ExternalOutput"] = Obj(
            ("sender", StrProp()), ("msgType", StrProp()),
            ("payload", new JsonObject { ["type"] = "object", ["additionalProperties"] = true })),
        ["IngressResponse"] = Obj(
            ("ok", BoolProp()), ("correlationId", StrProp()), ("envelopeId", StrProp()),
            ("ingressPod", StrProp()),
            ("externalOutputs", new JsonObject { ["type"] = "array", ["items"] = Ref("ExternalOutput") }),
            ("receiptId", StrProp("Inbox only")), ("status", StrProp("Inbox only")), ("outcome", StrProp("Inbox only"))),
        ["InternalDeliverRequest"] = Obj(
            ("envelopeId", StrProp()), ("correlationId", StrProp()),
            ("sender", StrProp()), ("target", StrProp()), ("msgType", StrProp()),
            ("ingressPod", StrProp()), ("receiverCommitOnly", BoolProp()),
            ("ingressRoot", BoolProp("Root of a public ingress request; the owner applies `[ingress] max_waiters_per_key` and may reply 429")),
            ("awaitCascade", BoolProp("Durable inbox: answer only after the whole cascade drained, and forward further hops the same way")),
            ("inboxRoot", BoolProp("Durable inbox root forwarded at receiver commit; the owner drains the cascade, then completes the shared inbox entry")),
            ("inboxRootEnvelopeId", StrProp("Envelope id of the durable inbox entry whose cascade this hop belongs to; the owner attributes its External outputs to it")),
            ("payload", new JsonObject { ["type"] = "object", ["additionalProperties"] = true })),
        ["CurateRequest"] = Obj(
            ("action", new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("promote", "discard"), ["default"] = "promote" }),
            ("index", IntProp("0-based staged entry index; required with expectedProposal, otherwise omit to apply to all staged entries")),
            ("expectedProposal", new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Apply only if both fields still match the staged proposal at index.",
                ["required"] = new JsonArray("proposedBy", "entry"),
                ["properties"] = new JsonObject { ["proposedBy"] = StrProp(), ["entry"] = StrProp() }
            })),
        ["CurateResponse"] = Obj(
            ("ok", BoolProp()), ("storeName", StrProp()), ("action", StrProp()), ("promoted", IntProp())),
        ["RoleTaskResponseRequest"] = Obj(
            ("response", new JsonObject { ["type"] = "object", ["description"] = "Typed response fields matching the task's response block", ["additionalProperties"] = true }),
            ("principal", StrProp("Responding principal (derived from JWT claims when authenticated via OIDC/JWT)")),
            ("reason", StrProp("Optional audit note")),
            ("signatureHex", StrProp("HMAC-SHA256 hex signature when using `SignedRoleTaskVerifier` (`autoorg.role_task.v1`)")),
            ("responseSha256", StrProp("Canonical SHA-256 hex digest of the validated response")),
            ("taskId", StrProp("Pending role task ID")),
            ("taskName", StrProp("Declared task name")),
            ("correlationId", StrProp()), ("actorName", StrProp()), ("actorKey", StrProp()), ("roleName", StrProp()), ("boundHash", StrProp()),
            ("expiresAt", IntProp("Unix seconds after which the signed response is refused"))),
        ["RoleTaskResponseResult"] = Obj(("resolved", BoolProp()), ("error", StrProp()))
    };

    private static JsonObject Op(
        string summary,
        string description,
        string tag,
        JsonArray? security = null,
        JsonArray? parameters = null,
        JsonObject? requestBody = null,
        JsonObject? responses = null)
    {
        var op = new JsonObject
        {
            ["tags"] = new JsonArray(tag),
            ["summary"] = summary,
            ["description"] = description
        };
        if (security is not null) op["security"] = security;
        if (parameters is not null) op["parameters"] = parameters;
        if (requestBody is not null) op["requestBody"] = requestBody;
        op["responses"] = responses ?? new JsonObject { ["200"] = JsonResp("OK", new JsonObject { ["type"] = "object" }) };
        return op;
    }

    private static JsonObject BackpressureResp()
    {
        var resp = JsonResp(
            "Shed by `[ingress]` admission control: `ingress_saturated` (`max_inflight`) or `key_saturated` (`max_waiters_per_key`). Retry after `Retry-After` seconds.",
            Ref("BackpressureResponse"));
        resp["headers"] = new JsonObject
        {
            ["Retry-After"] = new JsonObject
            {
                ["description"] = "Seconds to wait before retrying (1-300)",
                ["schema"] = new JsonObject { ["type"] = "integer" }
            }
        };
        return resp;
    }

    private static JsonObject IngressResponses(bool includePaused = false, bool inbox = false, bool isOrleans = false)
    {
        var r = new JsonObject
        {
            ["200"] = JsonResp(inbox
                ? "Processed to completion within the wait; today's body plus `receiptId`, `status`, and `outcome`"
                : "Message accepted and processed", Ref("IngressResponse")),
            ["400"] = JsonResp("`invalid_payload`: malformed JSON, duplicate fields, or a missing or invalid declared message field", Ref("ErrorResponse")),
            ["401"] = JsonResp("Invalid or missing HMAC signature / stale timestamp", Ref("ErrorResponse")),
            ["403"] = JsonResp("Spoofed internal actor/agent/role/timer principal or forbidden task response", Ref("ErrorResponse")),
            ["413"] = JsonResp("Request body exceeds 1 MiB limit", Ref("ErrorResponse")),
            ["422"] = JsonResp("Contract, ACL, or extern `ensures` violation", Ref("ErrorResponse")),
            ["429"] = BackpressureResp()
        };
        if (isOrleans)
            r["409"] = JsonResp("`bundle_rejected`: the actor is stopped, because its stored bundle does not meet the server's proof policy", Ref("ErrorResponse"));
        if (includePaused)
        {
            r["404"] = JsonResp("Unknown orgId", Ref("ErrorResponse"));
            r["503"] = JsonResp("Organization is paused", Ref("ErrorResponse"));
        }
        if (inbox)
        {
            var accepted = JsonResp("Durably admitted but not finished (async, or the wait expired). Poll `Location`.", Ref("IngressAcceptedResponse"));
            accepted["headers"] = new JsonObject
            {
                ["Location"] = new JsonObject { ["description"] = "`/v1/inbox/{receiptId}`", ["schema"] = new JsonObject { ["type"] = "string" } },
                ["Retry-After"] = new JsonObject { ["description"] = "Suggested poll delay in seconds", ["schema"] = new JsonObject { ["type"] = "integer" } }
            };
            r["202"] = accepted;
            r["404"] = JsonResp("Unknown target, `External`, or (after dispatch) a target removed by an upgrade", Ref("ErrorResponse"));
            r["409"] = JsonResp("`idempotency_conflict`: the envelope id was admitted with a different body", Ref("BackpressureResponse"));
            r["503"] = JsonResp("`scope_full`, `inbox_unavailable`, or `shutting_down`; retry after `Retry-After`", Ref("BackpressureResponse"));
            r["500"] = JsonResp("Dead-lettered (`internal_error`) within the wait", Ref("ErrorResponse"));
        }
        return r;
    }

    private static JsonArray PreferParam() => new(HeaderParam("Prefer",
        "RFC 7240: `respond-async` answers `202` right after the durable admit; `wait=N` waits up to N seconds (capped at `[ingress] max_prefer_wait_sec`). Not signed."));

    private static void AddInboxPaths(JsonObject paths, string prefix)
    {
        static JsonArray AdminSecurity() => WriteAuthSecurity();
        paths[$"{prefix}/inbox/{{receiptId}}"] = new JsonObject
        {
            ["get"] = Op(
                summary: "Read an ingress receipt",
                description: "The `receiptId` is the capability. With `ingress_hmac_secret` set the GET must also carry an ingress signature over `(GET, path, sender, correlationId, \"\", timestamp)` with an empty body, or the read credential. `Prefer: wait=N` long-polls while the entry is open. Public on the data-plane port.",
                tag: "Ingress",
                security: IngressAuthSecurity(),
                parameters: MergeParams(PathParam("receiptId", "`rcpt_…` from the submission response"), PreferParam()),
                responses: new JsonObject
                {
                    ["200"] = JsonResp("Receipt", Ref("InboxReceipt")),
                    ["401"] = JsonResp("Signature or read credential required", Ref("ErrorResponse")),
                    ["404"] = JsonResp("Unknown or expired receipt", Ref("ErrorResponse"))
                })
        };
        paths[$"{prefix}/inbox"] = new JsonObject
        {
            ["get"] = Op("List inbox entries", "Admin only. Filter with `status` (queued, leased, handed_off, completed, failed, dead, cancelled); page with `cursor` and `limit`.",
                "Ingress Admin", security: AdminSecurity(),
                parameters: new JsonArray(
                    new JsonObject { ["name"] = "status", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "string" } },
                    new JsonObject { ["name"] = "cursor", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "string" } },
                    new JsonObject { ["name"] = "limit", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "integer" } }),
                responses: new JsonObject { ["200"] = JsonResp("Entries", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")) })
        };
        paths[$"{prefix}/inbox/stats"] = new JsonObject
        {
            ["get"] = Op("Inbox statistics", "Admin only. Depth, oldest age, dead and handed-off counts, the deepest lanes, and dispatcher state.", "Ingress Admin", security: AdminSecurity(),
                responses: new JsonObject { ["200"] = JsonResp("Stats", new JsonObject { ["type"] = "object" }), ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")) })
        };
        JsonObject AdminMutation(string summary, string description) => Op(summary, description, "Ingress Admin", security: AdminSecurity(),
            parameters: new JsonArray(PathParam("envelopeId", "Inbox entry envelope id")),
            responses: new JsonObject
            {
                ["200"] = JsonResp("Applied", new JsonObject { ["type"] = "object" }),
                ["401"] = JsonResp("Unauthorized", Ref("ErrorResponse")),
                ["404"] = JsonResp("Unknown entry", Ref("ErrorResponse")),
                ["409"] = JsonResp("Entry is not in a status that allows this", Ref("ErrorResponse"))
            });
        paths[$"{prefix}/inbox/{{envelopeId}}/requeue"] = new JsonObject
        {
            ["post"] = AdminMutation("Requeue a dead entry", "Admin only. A lane-blocking head retries in place; any other dead entry re-joins its lane's tail.")
        };
        paths[$"{prefix}/inbox/{{envelopeId}}/cancel"] = new JsonObject
        {
            ["post"] = AdminMutation("Cancel a queued entry", "Admin only. Only while the entry is `queued`.")
        };
        paths[$"{prefix}/inbox/{{envelopeId}}"] = new JsonObject
        {
            ["delete"] = AdminMutation("Purge a terminal entry", "Admin only. Deleting a lane-blocking dead head unblocks the lane.")
        };
    }

    private static JsonObject RoleTaskResponses() => new()
    {
        ["200"] = JsonResp("Role task response recorded and actor resumed", Ref("RoleTaskResponseResult")),
        ["400"] = JsonResp("Malformed JSON or response failed task schema validation", Ref("ErrorResponse")),
        ["401"] = JsonResp("Bearer JWT required", Ref("ErrorResponse")),
        ["403"] = JsonResp("Invalid signature or unauthorized role principal", Ref("ErrorResponse")),
        ["404"] = JsonResp("Pending role task not found", Ref("ErrorResponse")),
        ["409"] = JsonResp("Role task already resolved, or (Orleans, `bundle_rejected`) recorded for an actor that is stopped by the proof policy", Ref("ErrorResponse"))
    };

    private static JsonArray IngressHeaderParameters() => new(
        HeaderParam("X-Sender", "Fallback external sender principal if omitted from JSON body"),
        HeaderParam("X-Correlation-Id", "Fallback correlation ID if omitted from JSON body"),
        HeaderParam("X-Idempotency-Key", "Fallback envelope ID for idempotent retries (`Idempotency-Key` also accepted)"),
        HeaderParam("X-AutoOrg-Signature", "HMAC-SHA256 signature (`sha256=<hex>`) when `[server].ingress_hmac_secret` is configured"),
        HeaderParam("X-AutoOrg-Timestamp", "Unix epoch seconds; required with `X-AutoOrg-Signature` and checked against `ingress_max_skew_sec`"));

    private static JsonArray MergeParams(params JsonNode[] items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            if (item is JsonArray sub)
            {
                foreach (var x in sub) arr.Add(x?.DeepClone());
            }
            else
            {
                arr.Add(item.DeepClone());
            }
        }
        return arr;
    }

    private static JsonObject InboxParameter(string name, int fallback) => new()
    {
        ["name"] = name, ["in"] = "query",
        ["schema"] = new JsonObject { ["type"] = "integer", ["default"] = fallback, ["minimum"] = name == "limit" ? 1 : 0,
            ["maximum"] = name == "limit" ? 500 : int.MaxValue }
    };

    private static JsonObject PathParam(string name, string desc) => new()
    {
        ["name"] = name, ["in"] = "path", ["required"] = true, ["description"] = desc, ["schema"] = new JsonObject { ["type"] = "string" }
    };

    private static JsonObject HeaderParam(string name, string desc) => new()
    {
        ["name"] = name, ["in"] = "header", ["required"] = false, ["description"] = desc, ["schema"] = new JsonObject { ["type"] = "string" }
    };

    private static JsonObject JsonBody(JsonObject schema, bool required) => new()
    {
        ["required"] = required,
        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } }
    };

    private static JsonObject JsonResp(string desc, JsonObject schema) => new()
    {
        ["description"] = desc,
        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } }
    };

    private static JsonObject Ref(string name) => new() { ["$ref"] = $"#/components/schemas/{name}" };
    private static JsonObject StrProp(string? desc = null) => desc is null ? new() { ["type"] = "string" } : new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject IntProp(string? desc = null) => desc is null ? new() { ["type"] = "integer" } : new() { ["type"] = "integer", ["description"] = desc };
    private static JsonObject BoolProp(string? desc = null) => desc is null ? new() { ["type"] = "boolean" } : new() { ["type"] = "boolean", ["description"] = desc };

    private static JsonObject Obj(params (string Name, JsonObject Schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (name, schema) in props) p[name] = schema;
        return new JsonObject { ["type"] = "object", ["properties"] = p };
    }

    private static JsonArray ReadAuthSecurity() => new(
        new JsonObject { ["BearerAuth"] = new JsonArray() },
        new JsonObject { ["ApiKeyAuth"] = new JsonArray() });

    private static JsonArray IngressAuthSecurity() => new(
        new JsonObject { ["HmacSignature"] = new JsonArray() });

    private static JsonArray WriteAuthSecurity() => new(
        new JsonObject { ["BearerAuth"] = new JsonArray() },
        new JsonObject { ["ApiKeyAuth"] = new JsonArray() });

    private static JsonArray RoleTaskAuthSecurity() => new(
        new JsonObject { ["BearerAuth"] = new JsonArray() },
        new JsonObject { ["ApiKeyAuth"] = new JsonArray() },
        new JsonObject { ["HmacSignature"] = new JsonArray() });

    private static JsonArray ClusterSecretSecurity() => new(
        new JsonObject { ["ClusterSecret"] = new JsonArray() });
}
