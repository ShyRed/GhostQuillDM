# Runtime image for the Native AOT binary (built by CI, see .github/workflows/release.yml).
# The build context holds linux-amd64/ and linux-arm64/ folders with the published files.
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute AS prep
RUN mkdir -p /data

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled
ARG TARGETOS
ARG TARGETARCH
WORKDIR /app
COPY ${TARGETOS}-${TARGETARCH}/ /app/
COPY --from=prep --chown=$APP_UID:$APP_UID /data /data
ENV GhostQuill__DataDirectory=/data \
    Urls=http://+:8080
VOLUME /data
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["/app/GhostQuillDM"]
