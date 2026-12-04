# syntax=docker/dockerfile:1
# One Dockerfile for all four .NET apps; PROJECT picks which one:
#   Scraper.Api | Scraper.Web | Scraper.Worker | Scraper.TestSite
ARG PROJECT=Scraper.Api

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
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
# The test site's editable pages are changed during the versioning demo.
RUN if [ -d pages ]; then chown -R app:app pages; fi
USER app
EXPOSE 8080
ENTRYPOINT ["/entrypoint.sh"]
