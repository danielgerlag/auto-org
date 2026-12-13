FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY publish/ /app/
COPY order-mesh.orgir.json /app/order-mesh.orgir.json
EXPOSE 8080 11111 30000
ENTRYPOINT ["dotnet", "ScaleOrleansHost.dll"]
