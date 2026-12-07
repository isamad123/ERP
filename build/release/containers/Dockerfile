# Container image of one host of the release (slice S1.53b, ruling Q7: container images plus the plain archive).
# Built from the unpacked release folder by the release workflow (.github/workflows/release.yml) or by hand:
#   docker build -f deploy/containers/Dockerfile --build-arg HOST=api -t erp-api:1.0.0 .
# HOST is api, worker or migrator. Settings come from the environment (the same names as api.env, worker.env, migrator.env written by install.sh);
# secrets are mounted or passed at run time, never baked in. The image adds the server tools the hosts call: Chromium (PDFs, BSD licence, Debian
# package), QPDF (protected payslip copies, Apache-2.0) and the PostgreSQL 16 client (backups and restore drills: the same major version as the server;
# PostgreSQL licence); fonts are embedded in the product (pdf-rendering.md). The .NET runtime is copied from Microsoft's ASP.NET image (Ubuntu's Chromium is a snap, which cannot run in a container).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS dotnet

FROM debian:trixie-slim
ARG HOST=api
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl gnupg tzdata libicu76 libssl3t64 zlib1g \
      chromium qpdf \
 && install -d /usr/share/postgresql-common/pgdg \
 && curl -fsSL https://www.postgresql.org/media/keys/ACCC4CF8.asc -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc \
 && echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt trixie-pgdg main" > /etc/apt/sources.list.d/pgdg.list \
 && apt-get update && apt-get install -y --no-install-recommends postgresql-client-16 \
 && apt-get purge -y curl gnupg && apt-get autoremove -y && rm -rf /var/lib/apt/lists/* \
 && useradd --system --uid 10001 --create-home --home-dir /var/lib/erp erp
COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
RUN ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet
COPY ./ /opt/erp/
ENV ERP_HOST=${HOST} DOTNET_RUNNING_IN_CONTAINER=true ASPNETCORE_URLS=http://+:8080 Pdf__NoSandbox=true Pdf__ChromiumPath=/usr/bin/chromium \
    Pdf__QpdfPath=/usr/bin/qpdf Backup__PostgresBin=/usr/lib/postgresql/16/bin ERP_PG_BIN=/usr/lib/postgresql/16/bin \
    Web__Root=/opt/erp/web Texts__ShippedPath=/opt/erp/web/shipped-texts.json Migrations__Root=/opt/erp/migrator/migrations
USER erp
WORKDIR /opt/erp
EXPOSE 8080
ENTRYPOINT ["/bin/sh", "-c", "case \"$ERP_HOST\" in api) exec dotnet /opt/erp/api/Erp.Host.Api.dll ;; worker) exec dotnet /opt/erp/worker/Erp.Host.Worker.dll ;; *) exec dotnet /opt/erp/migrator/Erp.Host.Migrator.dll \"$@\" ;; esac", "--"]
