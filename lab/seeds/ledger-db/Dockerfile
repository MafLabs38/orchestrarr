# The database of the ledger (test bed, fake data): Postgres 15, one database with a few entries
FROM postgres:15
ENV POSTGRES_PASSWORD=lab-not-a-secret POSTGRES_DB=ledger
COPY init.sql /docker-entrypoint-initdb.d/init.sql
EXPOSE 5432
