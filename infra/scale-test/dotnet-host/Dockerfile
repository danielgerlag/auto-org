FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY publish/ /app/
COPY order-mesh.orgir.json /app/order-mesh.orgir.json
COPY aorg.k8s.toml /app/aorg.k8s.toml
EXPOSE 8080
ENTRYPOINT ["dotnet", "ScaleDotNetHost.dll"]
