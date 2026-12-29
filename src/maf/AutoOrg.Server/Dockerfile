# The SDK stage runs on the build host and cross-publishes for the target
# architecture, so a multi-arch build (linux/amd64,linux/arm64) needs no emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/ src/
# Built into the server: the authoring guides and the starter organizations.
COPY skills/ skills/
COPY templates/ templates/
COPY docs/language/ docs/language/
RUN dotnet publish src/maf/AutoOrg.Server/AutoOrg.Server.csproj -c Release -a $TARGETARCH --self-contained false -o /app/publish --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app/publish .
# The binary listens on 127.0.0.1 unless AORG_HOST is set. This image is the published server, so both ports listen on every interface.
ENV AORG_HOST=0.0.0.0
ENV AORG_PORT=8080
EXPOSE 8080 8081 11111 30000
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
  CMD ["dotnet", "aorg-server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "aorg-server.dll"]
