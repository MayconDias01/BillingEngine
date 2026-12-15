FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

# Must be copied before any `dotnet restore` — it's what pins every package
# version solution-wide (Central Package Management). Without it, restore
# falls back to unconstrained transitive resolution and can hit a real
# version conflict (e.g. FluentValidation vs. FluentValidation.DependencyInjectionExtensions).
COPY Directory.Packages.props ./
COPY src/BillingEngine.Domain/BillingEngine.Domain.csproj src/BillingEngine.Domain/
COPY src/BillingEngine.Application/BillingEngine.Application.csproj src/BillingEngine.Application/
COPY src/BillingEngine.Infrastructure/BillingEngine.Infrastructure.csproj src/BillingEngine.Infrastructure/
COPY src/BillingEngine.API/BillingEngine.API.csproj src/BillingEngine.API/
RUN dotnet restore src/BillingEngine.API/BillingEngine.API.csproj

COPY src/ src/
RUN dotnet publish src/BillingEngine.API/BillingEngine.API.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
# curl is not present in this base image; the HEALTHCHECK below needs it.
# Installed as root, before switching to the unprivileged "app" user.
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
USER app
COPY --from=build /app/publish .
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --retries=3 CMD curl -f http://localhost:8080/health/live || exit 1
ENTRYPOINT ["dotnet", "BillingEngine.API.dll"]
