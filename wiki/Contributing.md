# Contributing

Report a bug or suggest a change in the [issue tracker](https://github.com/Tam-ma/tamma/issues). For a bug, include the steps that reproduce it, what you expected, and what happened.

## Build the backend

Install the .NET 8 SDK. From the repository root, run the following commands.

```sh
cd apps/tamma-elsa
dotnet restore
dotnet build
dotnet test
```

Backend tests use NUnit. Some integration tests start a PostgreSQL container and require Docker. See [Testing](saas/Testing) to run a single project or test class.

## Work on the wiki

Use Node.js 22 and the pnpm version in the root `package.json`. From the repository root, run the following commands.

```sh
pnpm install --filter @tamma/wiki-site...
pnpm --filter @tamma/wiki-site dev
```

Public articles live in `wiki/`. The wiki site's page list controls which articles appear on the site. Run the wiki typecheck, tests, and build before opening a pull request.

## Submit a change

Describe the issue, explain what changed, and list the checks you ran. Include reproduction steps for bug fixes.
