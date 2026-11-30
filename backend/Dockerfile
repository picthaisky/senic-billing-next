# ──────────────────────────────────────────────
# Build Stage (.NET 10)
# ──────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy solution and project files to restore dependencies
COPY ["SenicBilling.slnx", "./"]
COPY ["src/SenicBilling.API/SenicBilling.API.csproj", "src/SenicBilling.API/"]
COPY ["src/SenicBilling.Application/SenicBilling.Application.csproj", "src/SenicBilling.Application/"]
COPY ["src/SenicBilling.Domain/SenicBilling.Domain.csproj", "src/SenicBilling.Domain/"]
COPY ["src/SenicBilling.Infrastructure/SenicBilling.Infrastructure.csproj", "src/SenicBilling.Infrastructure/"]

RUN dotnet restore "src/SenicBilling.API/SenicBilling.API.csproj"

# Copy the rest of the source code and publish
COPY . .
WORKDIR "/src/src/SenicBilling.API"
RUN dotnet publish "SenicBilling.API.csproj" -c Release -o /app/publish /p:UseAppHost=false

# ──────────────────────────────────────────────
# Runtime Stage
# ──────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl fontconfig fonts-thai-tlwg && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .

# Which build this is (for example sha-0123abc). The health endpoints return it in the
# X-App-Version header, so a deployment can be confirmed from outside.
ARG APP_VERSION=dev
ENV APP_VERSION=$APP_VERSION

# 8080 = public API (proxied by nginx).
# 8081 = internal port for senic-tenants-platform (PlatformIntegration__InternalPort):
#        integration API and /health only. Never publish it to the host, never proxy it.
EXPOSE 8080
EXPOSE 8081

ENTRYPOINT ["dotnet", "SenicBilling.API.dll"]
