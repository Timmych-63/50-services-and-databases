# Catalog Service image: multi-stage build, compact alpine runtime, non-root.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src

COPY services/catalog-service/src/Catalog.Api/Catalog.Api.csproj services/catalog-service/src/Catalog.Api/
RUN dotnet restore services/catalog-service/src/Catalog.Api/Catalog.Api.csproj

COPY services/catalog-service/src/Catalog.Api/ services/catalog-service/src/Catalog.Api/
RUN dotnet publish services/catalog-service/src/Catalog.Api/Catalog.Api.csproj \
    -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
WORKDIR /app
RUN apk add --no-cache icu-libs
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
COPY --from=build /app/publish .

# Official .NET 10 images ship the non-root user "app".
USER app

EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production

ENTRYPOINT ["dotnet", "Catalog.Api.dll"]
