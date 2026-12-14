{{- define "aorg.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
The base name of every resource in the release. Derived names append up to 15 characters
("-orleans-schema", "-generated", "-postgresql-0"), so this is capped at 48 to keep each one within
the 63 characters Kubernetes allows for a name or label value. The aorg CLI applies the same rule.
*/}}
{{- define "aorg.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 48 | trimSuffix "-" }}
{{- else if contains (include "aorg.name" .) .Release.Name }}
{{- .Release.Name | trunc 48 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name (include "aorg.name" .) | trunc 48 | trimSuffix "-" }}
{{- end }}
{{- end }}

{{- define "aorg.labels" -}}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{ include "aorg.selectorLabels" . }}
app.kubernetes.io/version: {{ include "aorg.imageVersion" . | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "aorg.selectorLabels" -}}
app.kubernetes.io/name: {{ include "aorg.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "aorg.serverSelectorLabels" -}}
{{ include "aorg.selectorLabels" . }}
app.kubernetes.io/component: server
{{- end }}

{{- define "aorg.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "aorg.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{- define "aorg.secretName" -}}
{{- default (include "aorg.fullname" .) .Values.secrets.existingSecret }}
{{- end }}

{{- define "aorg.generatedSecretName" -}}
{{- printf "%s-generated" (include "aorg.fullname" .) | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/* The bundled PostgreSQL password. Kept on uninstall together with the data volume it belongs to. */}}
{{- define "aorg.dbSecretName" -}}
{{- printf "%s-db-auth" (include "aorg.fullname" .) }}
{{- end }}

{{- define "aorg.orleans" -}}
{{- if eq .Values.cluster.mode "orleans" }}true{{ end }}
{{- end }}

{{- define "aorg.orleansProvider" -}}
{{- if include "aorg.orleans" . }}{{ .Values.cluster.orleans.provider }}{{ end }}
{{- end }}

{{/* PostgreSQL is used for the actor store, the api-mode registry, or Orleans. */}}
{{- define "aorg.needPostgres" -}}
{{- if or (eq .Values.state.store "postgres") (eq (include "aorg.orleansProvider" .) "postgres") (eq .Values.server.mode "api") }}true{{ end }}
{{- end }}

{{- define "aorg.needRedis" -}}
{{- if eq (include "aorg.orleansProvider" .) "redis" }}true{{ end }}
{{- end }}

{{- define "aorg.postgresHost" -}}
{{- if .Values.postgresql.bundled }}{{ printf "%s-postgresql" (include "aorg.fullname" .) }}{{ else }}{{ .Values.postgresql.external.host }}{{ end }}
{{- end }}
{{- define "aorg.postgresPort" -}}
{{- if .Values.postgresql.bundled }}5432{{ else }}{{ .Values.postgresql.external.port }}{{ end }}
{{- end }}
{{- define "aorg.postgresDatabase" -}}
{{- if .Values.postgresql.bundled }}{{ .Values.postgresql.database }}{{ else }}{{ .Values.postgresql.external.database }}{{ end }}
{{- end }}
{{- define "aorg.postgresUser" -}}
{{- if .Values.postgresql.bundled }}{{ .Values.postgresql.username }}{{ else }}{{ .Values.postgresql.external.username }}{{ end }}
{{- end }}
{{- define "aorg.postgresSslMode" -}}
{{- if .Values.postgresql.bundled }}Disable{{ else }}{{ .Values.postgresql.external.sslMode }}{{ end }}
{{- end }}
{{- define "aorg.postgresTrust" -}}
{{- if .Values.postgresql.bundled }}false{{ else }}{{ .Values.postgresql.external.trustServerCertificate }}{{ end }}
{{- end }}

{{/* Secret and key that hold the PostgreSQL password. */}}
{{- define "aorg.postgresPasswordSecret" -}}
{{- if .Values.postgresql.bundled }}{{ include "aorg.dbSecretName" . }}
{{- else if .Values.postgresql.external.existingSecret }}{{ .Values.postgresql.external.existingSecret }}
{{- else }}{{ include "aorg.generatedSecretName" . }}{{ end }}
{{- end }}
{{- define "aorg.postgresPasswordKey" -}}
{{- if and (not .Values.postgresql.bundled) .Values.postgresql.external.existingSecret }}{{ .Values.postgresql.external.existingSecretPasswordKey }}{{ else }}postgres-password{{ end }}
{{- end }}

{{/* True when the Orleans connection string comes from a Secret rather than being composed in the pod spec. */}}
{{- define "aorg.orleansConnFromSecret" -}}
{{- $o := .Values.cluster.orleans -}}
{{- if or $o.connectionString $o.existingSecret }}true
{{- else if and (eq $o.provider "redis") (not .Values.redis.bundled) }}true
{{- end }}
{{- end }}
{{- define "aorg.orleansConnSecret" -}}
{{- $o := .Values.cluster.orleans -}}
{{- if $o.existingSecret }}{{ $o.existingSecret }}
{{- else if $o.connectionString }}{{ include "aorg.generatedSecretName" . }}
{{- else if .Values.redis.external.existingSecret }}{{ .Values.redis.external.existingSecret }}
{{- else }}{{ include "aorg.generatedSecretName" . }}{{ end }}
{{- end }}
{{- define "aorg.orleansConnKey" -}}
{{- $o := .Values.cluster.orleans -}}
{{- if $o.existingSecret }}{{ $o.existingSecretKey }}
{{- else if $o.connectionString }}orleans-connection-string
{{- else if .Values.redis.external.existingSecret }}{{ .Values.redis.external.existingSecretKey }}
{{- else }}redis-connection-string{{ end }}
{{- end }}

{{- define "aorg.foundrySecretName" -}}
{{- default (include "aorg.generatedSecretName" .) .Values.models.foundry.existingSecret }}
{{- end }}
{{- define "aorg.foundrySecretKey" -}}
{{- if .Values.models.foundry.existingSecret }}{{ .Values.models.foundry.existingSecretKey }}{{ else }}azure-client-secret{{ end }}
{{- end }}
{{- define "aorg.foundrySecretSet" -}}
{{- if and (eq .Values.models.provider "foundry") (or .Values.models.foundry.existingSecret .Values.models.foundry.clientSecret) }}true{{ end }}
{{- end }}

{{- define "aorg.orgFileName" -}}
{{- if .Values.org.content }}{{ .Values.org.fileName }}{{ else if .Values.org.existingConfigMap }}{{ .Values.org.fileName }}{{ else }}org.aorg{{ end }}
{{- end }}

{{/* The image reference. A digest pins the image: repository@digest, or repository:tag@digest when a tag is also set. */}}
{{- define "aorg.image" -}}
{{- if .Values.image.digest }}{{ if .Values.image.tag }}{{ printf "%s:%s@%s" .Values.image.repository (toString .Values.image.tag) .Values.image.digest }}{{ else }}{{ printf "%s@%s" .Values.image.repository .Values.image.digest }}{{ end }}
{{- else }}{{ printf "%s:%s" .Values.image.repository (toString (.Values.image.tag | default .Chart.AppVersion)) }}{{ end }}
{{- end }}

{{/* A label-safe version for app.kubernetes.io/version: the tag, else the start of the digest, else the chart app version. */}}
{{- define "aorg.imageVersion" -}}
{{- if .Values.image.tag }}{{ .Values.image.tag }}
{{- else if .Values.image.digest }}{{ .Values.image.digest | trimPrefix "sha256:" | trunc 12 }}
{{- else }}{{ .Chart.AppVersion }}{{ end }}
{{- end }}

{{- define "aorg.imagePullPolicy" -}}
{{- if .Values.image.pullPolicy }}{{ .Values.image.pullPolicy }}{{ else if .Values.image.digest }}IfNotPresent{{ else if eq (toString .Values.image.tag) "latest" }}Always{{ else }}IfNotPresent{{ end }}
{{- end }}

{{/* Returns an existing Secret value, or a new random one. Keeps generated values stable across upgrades. */}}
{{- define "aorg.keep" -}}
{{- $secret := lookup "v1" "Secret" .ctx.Release.Namespace .name -}}
{{- if and $secret $secret.data (hasKey $secret.data .key) -}}
{{- index $secret.data .key | b64dec -}}
{{- else -}}
{{- randAlphaNum 40 -}}
{{- end -}}
{{- end }}

{{- define "aorg.validate" -}}
{{- $v := .Values -}}
{{- if and $v.image.digest (not (regexMatch "^sha256:[a-f0-9]{64}$" (toString $v.image.digest))) }}{{ fail "image.digest must look like sha256:<64 hex characters>." }}{{ end }}
{{- if eq (int $v.cluster.orleans.siloPort) (int $v.cluster.orleans.gatewayPort) }}{{ fail "cluster.orleans.siloPort and gatewayPort must differ." }}{{ end }}
{{- if not (has $v.server.mode (list "appliance" "api")) }}{{ fail "server.mode must be appliance or api." }}{{ end }}
{{- if not (has $v.state.store (list "file" "postgres" "memory")) }}{{ fail "state.store must be file, postgres, or memory." }}{{ end }}
{{- if not (has $v.cluster.mode (list "none" "orleans")) }}{{ fail "cluster.mode must be none or orleans." }}{{ end }}
{{- if not (has $v.models.provider (list "none" "foundry")) }}{{ fail "models.provider must be none or foundry. Set bindings.content for other providers." }}{{ end }}
{{- if include "aorg.orleans" . }}
{{- if not (has $v.cluster.orleans.provider (list "postgres" "redis")) }}{{ fail "cluster.orleans.provider must be postgres or redis." }}{{ end }}
{{- if eq $v.state.store "file" }}{{ fail "cluster.mode=orleans keeps grain state in the Orleans store. Use state.store=memory or postgres." }}{{ end }}
{{- if eq $v.server.mode "api" }}{{ fail "server.mode=api does not run Orleans. Use cluster.mode=none." }}{{ end }}
{{- end }}
{{- if and (eq $v.state.store "file") (gt (int $v.replicaCount) 1) }}{{ fail "state.store=file allows one writer. Use replicaCount=1, or state.store=postgres, or cluster.mode=orleans." }}{{ end }}
{{- if and (eq $v.server.mode "api") (ne $v.state.store "postgres") }}{{ fail "server.mode=api keeps the org registry in PostgreSQL. Use state.store=postgres." }}{{ end }}
{{- if and (gt (int $v.replicaCount) 1) (not (include "aorg.orleans" .)) (ne $v.state.store "postgres") }}{{ fail "More than one replica needs cluster.mode=orleans or state.store=postgres." }}{{ end }}
{{- if and (include "aorg.needPostgres" .) (not $v.postgresql.bundled) (not $v.postgresql.external.host) }}
{{- if not (and (eq (include "aorg.orleansProvider" .) "postgres") (or $v.cluster.orleans.connectionString $v.cluster.orleans.existingSecret) (ne $v.state.store "postgres") (ne $v.server.mode "api")) }}
{{- fail "PostgreSQL is needed. Set postgresql.bundled=true or postgresql.external.host." }}
{{- end }}
{{- end }}
{{- if and (include "aorg.needRedis" .) (not $v.redis.bundled) (not $v.redis.external.connectionString) (not $v.redis.external.existingSecret) (not $v.cluster.orleans.connectionString) (not $v.cluster.orleans.existingSecret) }}
{{- fail "Orleans on Redis needs redis.bundled=true, redis.external.connectionString, or redis.external.existingSecret." }}
{{- end }}
{{- if and (eq $v.server.mode "appliance") (not (has $v.org.fileName (list "org.aorg" "org.orgir.json"))) }}{{ fail "org.fileName must be org.aorg or org.orgir.json." }}{{ end }}
{{- end }}
