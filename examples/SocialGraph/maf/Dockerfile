# Build from repo root:
#   docker build -f examples/SocialGraph/maf/Dockerfile -t social-graph-maf .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish examples/SocialGraph/maf/SocialGraph.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
COPY examples/SocialGraph/social.aorg /app/social.aorg
COPY examples/SocialGraph/bindings /app/bindings
COPY examples/SocialGraph/web /app/web
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "SocialGraph.dll"]
