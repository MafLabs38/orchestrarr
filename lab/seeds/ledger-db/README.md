# ledger-db

The database of the ledger, a test-bed repository of the lab: a Postgres image with one database (`ledger`) and a few fake entries.
Its major version is behind on purpose (CASE-12): the data lives in the container, so a new major version needs the data saved before and loaded again after.
