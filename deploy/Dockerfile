FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Studio/Studio.csproj Studio/
ARG NUGET_SOURCE=https://api.nuget.org/v3/index.json
RUN dotnet restore Studio/Studio.csproj --source "$NUGET_SOURCE"
COPY Studio/ Studio/
COPY public/ public/
COPY schema.sql ./
COPY relay/config.example.json relay/
RUN dotnet publish Studio/Studio.csproj -c Release --no-restore -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 STUDIO_PORT=8080 STUDIO_BIND_HOST=0.0.0.0 BIND_HOST=0.0.0.0 PORT=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "ai-studio.dll", "--gateway"]
