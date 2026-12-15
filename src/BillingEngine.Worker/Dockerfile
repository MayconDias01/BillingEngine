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
COPY src/BillingEngine.Worker/BillingEngine.Worker.csproj src/BillingEngine.Worker/
RUN dotnet restore src/BillingEngine.Worker/BillingEngine.Worker.csproj

COPY src/ src/
RUN dotnet publish src/BillingEngine.Worker/BillingEngine.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
USER app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "BillingEngine.Worker.dll"]
