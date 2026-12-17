{{/* Generated aorg.toml. Values in ${VAR} are expanded by the server from the environment. */}}
{{- define "aorg.bindings" -}}
{{- if eq .Values.state.store "file" -}}
[actors]
backend = "json_dir"
path = "/state/actors"
{{ else if eq .Values.state.store "postgres" -}}
[actors]
backend = "postgres"
connection_string = "Host=${PG_HOST};Port=${PG_PORT};Database=${PG_DATABASE};Username=${PG_USER};Password=${PG_PASSWORD};SSL Mode={{ include "aorg.postgresSslMode" . }};Trust Server Certificate={{ include "aorg.postgresTrust" . }}"
{{ end }}
[server]
admin_api_key = "${ADMIN_API_KEY}"
role_task_mode = "{{ .Values.server.approvals }}"

[ingress]
sync_wait_sec = {{ .Values.server.ingressSyncWaitSeconds | int }}
{{- if eq .Values.models.provider "foundry" }}

[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"
{{- range list "fast-llm" "sales-llm" "legal-llm" "default-llm" "support-llm" "org-llm" "chat-llm" "ops-llm" "builder-llm" "reviewer-llm" "coding-frontier" "adversarial-alt-family" "writer-llm" "director-llm" "qa-llm" "triage-llm" "village-llm" "standard" }}

[models.tiers."{{ . }}"]
provider = "foundry"
protocol = "chat_completions"
deployment = "{{ $.Values.models.modelId }}"
{{- end }}

[judges.decision_tiers."fast-judge"]
provider = "foundry"
mode = "native_decisions"
deployment = "{{ .Values.models.modelId }}"
{{- end }}
{{ end }}
