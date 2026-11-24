# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/WebhookRelay/WebhookRelay.csproj src/WebhookRelay/
RUN dotnet restore src/WebhookRelay/WebhookRelay.csproj
COPY src/ src/
RUN dotnet publish src/WebhookRelay/WebhookRelay.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 \
    Relay__ConnectionString="Data Source=/data/relay.db"
RUN mkdir /data && chown app:app /data
VOLUME /data
EXPOSE 8080
COPY --from=build /app .
USER app
ENTRYPOINT ["dotnet", "WebhookRelay.dll"]
