# Reference aorg-server image for infra/aws.
# infra/aws/ecs/build.sh stages this file next to src/, order-mesh.aorg, and
# aorg.aws.toml. The repo .dockerignore excludes infra/, so a repo-root
# `docker build -f` of this file cannot see those paths.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ src/
COPY skills/ skills/
COPY templates/ templates/
COPY docs/language/ docs/language/
RUN dotnet publish src/maf/AutoOrg.Server/AutoOrg.Server.csproj -c Release -o /app/publish --nologo

# noble-chiseled has no shell and no curl. Do not add a CMD-SHELL health check.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app/publish .
COPY order-mesh.aorg /app/order-mesh.aorg
COPY aorg.aws.toml /app/aorg.aws.toml
# The binary listens on 127.0.0.1 unless AORG_HOST is set. Both ports listen on every interface so the ALB and the instance can reach them.
ENV AORG_HOST=0.0.0.0
ENV AORG_PORT=8080
EXPOSE 8080 8081
ENTRYPOINT ["dotnet", "aorg-server.dll"]
