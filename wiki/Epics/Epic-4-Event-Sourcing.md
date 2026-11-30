# Recording events

The backend stores events in PostgreSQL through Entity Framework Core. The repository implementation lives in `apps/tamma-elsa/src/Tamma.Data/Repositories/EventRepository.cs`. It provides a record of changes that other parts of the backend can read.

See the [architecture overview](../Architecture.md) for the other backend projects.

## Following one run

Events carry identifiers that associate activity with a workflow run or issue. The replay code reads a run's events in order to reconstruct its state at a particular point. This lets a developer investigate a failure without running the workflow again. See `Tamma.Api/Services/Engine/Replay/ReplayReconstructor.cs`.
