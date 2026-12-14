FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ src/
RUN dotnet publish src/maf/AutoOrg.Server/AutoOrg.Server.csproj -c Release -o /app/publish --nologo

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
