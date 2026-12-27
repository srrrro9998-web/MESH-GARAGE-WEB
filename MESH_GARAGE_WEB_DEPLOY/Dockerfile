FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish MESH.Garage.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_ENVIRONMENT=Production
ENV MESH_PUBLIC_SITE=true
ENV MESH_DATA_DIR=/var/data
EXPOSE 8080
ENTRYPOINT ["dotnet", "MESH.Garage.dll"]
