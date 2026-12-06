# Order Service image: multi-stage build, compact alpine runtime, non-root.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src

COPY services/order-service/src/Order.Api/Order.Api.csproj services/order-service/src/Order.Api/
RUN dotnet restore services/order-service/src/Order.Api/Order.Api.csproj

COPY services/order-service/src/Order.Api/ services/order-service/src/Order.Api/
RUN dotnet publish services/order-service/src/Order.Api/Order.Api.csproj \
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

ENTRYPOINT ["dotnet", "Order.Api.dll"]
