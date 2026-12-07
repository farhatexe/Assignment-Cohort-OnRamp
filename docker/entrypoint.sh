#!/bin/sh
# Starts a .NET app. When the generated secrets are mounted (/secrets/env), it builds the
# connection strings and auth settings from them. Values already set in the environment win,
# so you can point a container at another database without editing this file.
set -eu

if [ -f /secrets/env ]; then
    . /secrets/env

    if [ "${Database__Provider:-PostgreSql}" = "SqlServer" ]; then
        : "${ConnectionStrings__Scraper:=Server=sqlserver;Database=scraper;User Id=sa;Password=${SQLSERVER_PASSWORD};TrustServerCertificate=True}"
    else
        : "${ConnectionStrings__Scraper:=Host=postgres;Database=scraper;Username=scraper;Password=${POSTGRES_PASSWORD};GSS Encryption Mode=Disable}"
    fi
    : "${ConnectionStrings__RabbitMq:=amqp://scraper:${RABBITMQ_PASSWORD}@rabbitmq:5672/}"
    : "${ConnectionStrings__Redis:=redis:6379,password=${REDIS_PASSWORD},abortConnect=false}"
    : "${Auth__JwtKey:=${JWT_KEY}}"
    : "${Auth__AdminPassword:=${ADMIN_PASSWORD}}"
    : "${Auth__ViewerPassword:=${VIEWER_PASSWORD}}"
    export ConnectionStrings__Scraper ConnectionStrings__RabbitMq ConnectionStrings__Redis \
           Auth__JwtKey Auth__AdminPassword Auth__ViewerPassword
fi

exec dotnet "/app/${APP_DLL}" "$@"
