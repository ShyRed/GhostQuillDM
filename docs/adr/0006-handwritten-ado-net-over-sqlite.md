# Hand-written ADO.NET over Microsoft.Data.Sqlite, no ORM

Data access is hand-written SQL through Microsoft.Data.Sqlite behind small repository classes. Schema migrations are numbered SQL scripts embedded in the executable, tracked with SQLite's `user_version` and applied at startup. SQLite runs in WAL mode.

EF Core is not usable under Native AOT, and Dapper.AOT's source generator has a reported failure mode where it silently generates nothing. The schema is small enough that hand-written SQL is cheap and removes that risk. SQLite also gives us FTS5 for retrieval without extra infrastructure.

One exception to "schema from numbered migrations": the memory index of #20 is two FTS5 tables per adventure that the server creates, keeps in step and drops at run time ([ADR-0028](0028-memory-index-tables-per-adventure-created-by-the-server.md)).
