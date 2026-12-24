FROM node:26-alpine AS build
WORKDIR /app
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
ARG VITE_AUTH0_DOMAIN
ARG VITE_AUTH0_CLIENT_ID
ARG VITE_AUTH0_AUDIENCE
ARG VITE_MANAGED_VERIFICATION_ENABLED
ARG VITE_DEPLOYMENT_ENVIRONMENT=production
ARG VITE_BILLING_ENABLED=false
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.29-alpine
USER root
RUN apk upgrade --no-cache
USER 101
ENV API_FORWARDED_FOR_HEADER='$remote_addr'
ENV API_UPSTREAM_CA_FILE=/etc/ssl/certs/ca-certificates.crt
ENV BILLING_PROXY_ENABLED=false
ENV BILLING_API_UPSTREAM_CA_FILE=/etc/ssl/certs/ca-certificates.crt
ENV NGINX_ENVSUBST_FILTER=^(API_UPSTREAM|API_FORWARDED_FOR_HEADER|API_UPSTREAM_CA_FILE|BILLING_PROXY_ENABLED|BILLING_API_UPSTREAM|BILLING_API_UPSTREAM_CA_FILE)$
COPY --chmod=755 web/validate-billing-proxy.envsh /docker-entrypoint.d/15-validate-billing-proxy.envsh
COPY web/nginx.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /app/dist/ /usr/share/nginx/html/
EXPOSE 8080
