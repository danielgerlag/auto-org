# Build from repo root:
#   docker build -f examples/RememberingChatBot/maf/Dockerfile -t remembering-chatbot-maf .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish examples/RememberingChatBot/maf/RememberingChatBot.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
COPY examples/RememberingChatBot/chatbot.aorg /app/chatbot.aorg
COPY examples/RememberingChatBot/bindings /app/bindings
COPY examples/RememberingChatBot/web /app/web
ENV PORT=8080
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s CMD curl -fsS http://127.0.0.1:8080/healthz || exit 1
ENTRYPOINT ["dotnet", "RememberingChatBot.dll"]
