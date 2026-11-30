# Testing

The C# backend uses NUnit. Tests live under `apps/tamma-elsa/tests`. Integration tests that start PostgreSQL with Testcontainers need Docker.

## Running locally

```bash
cd apps/tamma-elsa
dotnet test

# Single project:
dotnet test tests/Tamma.Api.Tests

# Filter to a class:
dotnet test --filter "FullyQualifiedName~ContentSanitizerTests"
```
