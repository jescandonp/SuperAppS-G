# Imagen Debian (no Alpine ni chiseled): trae ICU y tzdata, que la API necesita para la cultura es-CO
# y para calcular vencimientos en hora de Bogota. No activar InvariantGlobalization.
# Contexto de build: esta carpeta (apps/sg-superapp-api).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY sg-superapp-api.csproj ./
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# tzdata e ICU ya vienen en la imagen base de Debian. Liberation Sans: metricamente compatible con Arial y redistribuible. La usa CertificateFontResolver.
RUN apt-get update \
    && apt-get install -y --no-install-recommends fonts-liberation \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .

ENV TZ=America/Bogota \
    ASPNETCORE_URLS=http://+:8080 \
    SG_CERTIFICATES_PDF_DIR=/data/certificates \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0

# Los PDF emitidos viven en un volumen: sin el, cada redeploy los borraria.
RUN useradd --system --uid 10001 sgapp && mkdir -p /data/certificates && chown -R sgapp /data
USER sgapp
VOLUME /data/certificates
EXPOSE 8080
ENTRYPOINT ["dotnet", "sg-superapp-api.dll"]
