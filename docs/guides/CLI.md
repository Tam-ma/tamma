# Local CLI and migration

[TammaDesktop](https://github.com/Tam-ma/tamma-desktop) maintains the local application and native CLI. For SaaS deployment see [Installation & Setup](../../wiki/saas/Installation.md).

For an existing local installation, retain its database, volumes and CLI version while migrating. Use the [published CLI releases](https://github.com/Tam-ma/tamma/releases) for earlier binaries and the [legacy command guide](https://github.com/Tam-ma/tamma/blob/08b115a5c9092b4653ac9e4060803ed91a1410fa/docs/guides/CLI.md) for their options.

The [Story 47-2 revision](https://github.com/Tam-ma/tamma/tree/08b115a5c9092b4653ac9e4060803ed91a1410fa) contains the matching exporter and offline reader. Follow the [signed export and verification instructions](../stories/epic-47/story-47-2/local-export-v1-contract.md). The [D1-3 import specification](https://github.com/Tam-ma/tamma-desktop/tree/main/docs/stories/epic-D1/story-D1-3) describes the required receipt and repeated-import checks. Verify those against your archive before retiring your original installation.
