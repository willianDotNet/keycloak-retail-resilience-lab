FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY keycloak-retail-resilience-lab.slnx ./
COPY src/ProtectedCatalog.Api/ProtectedCatalog.Api.csproj src/ProtectedCatalog.Api/
RUN dotnet restore src/ProtectedCatalog.Api/ProtectedCatalog.Api.csproj

COPY src/ProtectedCatalog.Api/ src/ProtectedCatalog.Api/
RUN dotnet publish src/ProtectedCatalog.Api/ProtectedCatalog.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
EXPOSE 8080

ENV ASPNETCORE_URLS=http://+:8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ProtectedCatalog.Api.dll"]
