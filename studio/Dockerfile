# LiteCMS Studio: builds the server (tsc) and web app (Vite), then runs on Node 22 without dev dependencies.
# Used by ../docker-compose.yml (profile "apps"); build context is this folder.

FROM node:22-bookworm-slim AS build
WORKDIR /app
COPY package.json package-lock.json .npmrc ./
RUN npm ci
COPY server/ server/
COPY web/ web/
# The image is Debian (glibc): drop the Agent SDK's musl CLI binary, which npm installs alongside (~370 MB).
RUN npm run build && npm prune --omit=dev \
 && rm -rf node_modules/@anthropic-ai/claude-agent-sdk-*-musl \
 && chmod -R a+rX /app   # source files may be private (600); the app runs as the non-root node user

FROM node:22-bookworm-slim
ENV NODE_ENV=production \
    PORT=5090 \
    STUDIO_DATA=/data
WORKDIR /app
COPY --from=build /app/package.json ./
COPY --from=build /app/node_modules node_modules/
COPY --from=build /app/dist dist/
# /data holds Studio's encrypted key store; owned by the non-root node user.
RUN mkdir -p /data && chown node /data
USER node
EXPOSE 5090
CMD ["node", "dist/server/index.js"]
