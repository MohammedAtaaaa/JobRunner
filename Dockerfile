# syntax=docker/dockerfile:1

# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy the project file first so restore is cached between code changes.
COPY JobRunner.Api.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish -c Release -o /app /p:UseAppHost=false

# ---- run ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app ./

ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

# The host tells the app which port to bind (see Program.cs); 8080 is just a default.
EXPOSE 8080

ENTRYPOINT ["dotnet", "JobRunner.Api.dll"]
