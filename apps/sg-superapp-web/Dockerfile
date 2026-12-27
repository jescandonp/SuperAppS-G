# Frontend estatico servido por Caddy, que tambien hace de proxy hacia la API (mismo origen: la cookie de
# sesion es SameSite=Strict y no viaja entre dominios distintos).
FROM node:22-alpine AS build
WORKDIR /src
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
# /api relativo: el navegador le habla al mismo dominio que sirvio la pagina.
ARG VITE_API_BASE_URL=/api
ENV VITE_API_BASE_URL=$VITE_API_BASE_URL
RUN npm run build

FROM caddy:2-alpine
COPY --from=build /src/dist /srv
COPY Caddyfile /etc/caddy/Caddyfile
