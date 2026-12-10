FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY src/LanFileServer.Server/*.csproj src/LanFileServer.Server/
RUN dotnet restore src/LanFileServer.Server/LanFileServer.Server.csproj
COPY *.cs ./
COPY src/LanFileServer.Server/*.cs src/LanFileServer.Server/
RUN dotnet publish src/LanFileServer.Server/LanFileServer.Server.csproj -c Release --no-restore -o /out -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
RUN mkdir /state && chown app:app /state && chmod 0700 /state
ENV LANFILESERVER_CONFIG_DIR=/state/server
USER app
ENTRYPOINT ["dotnet", "LanFileServer.Server.dll"]
CMD ["--local-only"]
