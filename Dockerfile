# Static vendor assets are built once; no Node.js in the runtime image.
FROM --platform=$BUILDPLATFORM node:24-bookworm-slim AS assets
WORKDIR /assets
RUN npm install --ignore-scripts --no-audit --no-fund --save-exact bootstrap@5.3.8 chart.js@4.5.1 \
    && mkdir vendor \
    && cp node_modules/bootstrap/dist/css/bootstrap.min.css vendor/ \
    && (cp node_modules/chart.js/dist/chart.umd.js vendor/chart.umd.js || cp node_modules/chart.js/dist/chart.umd.min.js vendor/chart.umd.js) \
    && cp node_modules/bootstrap/LICENSE vendor/bootstrap-LICENSE.txt \
    && (cp node_modules/chart.js/LICENSE.md vendor/chartjs-LICENSE.md || cp node_modules/chart.js/LICENSE vendor/chartjs-LICENSE.md)

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json .
COPY src/EnergyCompare/EnergyCompare.csproj src/EnergyCompare/
RUN dotnet restore src/EnergyCompare/EnergyCompare.csproj -a $TARGETARCH
COPY src/EnergyCompare/ src/EnergyCompare/
COPY --from=assets /assets/vendor/ src/EnergyCompare/wwwroot/vendor/
RUN dotnet publish src/EnergyCompare/EnergyCompare.csproj -c Release -a $TARGETARCH --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    TZ=Europe/Amsterdam \
    ConnectionStrings__Default="Data Source=/data/energycompare.db"
RUN mkdir -p /data && chown app:app /data
COPY --from=build /app/publish .
USER app
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD ["bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3 && read -r line <&3 && [[ $line == *' 200 '* ]]"]
ENTRYPOINT ["dotnet", "EnergyCompare.dll"]
