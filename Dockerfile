# The orchestrator (docs/adr/0008-portable-deployment.md). Runs as the non-root `app` user
# (uid 1654) of the chiseled .NET image; the deployment adds the Docker socket's group.
FROM mcr.microsoft.com/dotnet/sdk:10.0.302-noble@sha256:72dd743782f2ae7e5476fd64f6a460045e3998dc862218b80e6944cba79a01b0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/RunnerOrchestrator/RunnerOrchestrator.csproj src/RunnerOrchestrator/packages.lock.json src/RunnerOrchestrator/
RUN dotnet restore src/RunnerOrchestrator/RunnerOrchestrator.csproj --locked-mode
COPY src/ src/
RUN dotnet publish src/RunnerOrchestrator/RunnerOrchestrator.csproj --configuration Release --no-restore --output /app

FROM mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled@sha256:d7841dcba3234bd757f835cdaf03de1cae42b301e7f19677cd87a7bbc2064b27
LABEL org.opencontainers.image.source="https://github.com/thiagoluga/gh-runners-orchestrator" \
      org.opencontainers.image.description="Orchestrator of ephemeral GitHub Actions runners" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app ./
USER app
ENTRYPOINT ["dotnet", "RunnerOrchestrator.dll"]
