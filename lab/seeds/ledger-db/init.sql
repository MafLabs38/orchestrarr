CREATE TABLE entries (
    id serial PRIMARY KEY,
    note text NOT NULL
);

INSERT INTO entries (note) VALUES ('opening balance'), ('first payment'), ('second payment');
