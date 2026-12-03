# Builds one of the .NET hosts: --build-arg APP=LiteCMS.MCP or APP=LiteCMS.Worker.
# Used by docker-compose.yml (profile "apps"); build context is the repo root.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG APP
ARG TARGETARCH
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ src/
# Publish for the image's Linux architecture only (keeps ONNX Runtime's other native libraries out).
RUN test -n "$APP" \
 && RID="linux-$([ "$TARGETARCH" = "amd64" ] && echo x64 || echo arm64)" \
 && dotnet publish "src/$APP/$APP.csproj" -c Release -r "$RID" --self-contained false -o /app /p:UseAppHost=false \
 && chmod -R a+rX /app   # source files may be private (600); the app runs as a non-root user

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG APP
ENV APP_DLL=$APP.dll \
    DOTNET_gcServer=0 \
    LiteCMS__PublishRoot=/data/published \
    LiteCMS__DataProtectionKeysPath=/data/keys \
    LiteCMS__Embeddings__ModelPath=/models/bge-small-en-v1.5/model.onnx
WORKDIR /app
COPY --from=build /app .
# Mount points owned by the image's non-root user, so new named volumes inherit it.
RUN mkdir -p /data/published /data/keys /models && chown -R $APP_UID /data
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\" \"$@\"", "--"]
