# syntax=docker/dockerfile:1
# One Dockerfile for all four .NET apps; PROJECT picks which one:
#   Scraper.Api | Scraper.Web | Scraper.Worker | Scraper.TestSite
ARG PROJECT=Scraper.Api

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
COPY graph/ontology.json graph/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish "src/${PROJECT}/${PROJECT}.csproj" -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG PROJECT
ENV APP_DLL=${PROJECT}.dll \
    ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app
COPY --from=build /app .
COPY config/ config/
COPY --chmod=755 docker/entrypoint.sh /entrypoint.sh
# Worker: the .NET Playwright client starts its Node.js driver even when it only connects to
# the remote browser service. That driver needs libatomic1 (not in this slim image), and
# NuGet drops its execute bit.
# Test site: its editable pages are changed during the versioning demo.
RUN if [ -d .playwright ]; then \
        apt-get update && apt-get install -y --no-install-recommends libatomic1 && rm -rf /var/lib/apt/lists/* \
        && chmod +x .playwright/node/*/node; \
    fi \
 && if [ -d pages ]; then chown -R app:app pages; fi
USER app
EXPOSE 8080
ENTRYPOINT ["/entrypoint.sh"]
