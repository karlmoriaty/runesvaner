# Public API baseline

These `*.api.txt` files are the public surface of every packable Runesvaner assembly (one file per package).
They exist so an accidental breaking change fails CI instead of shipping in a preview package.

- **CI check:** `dotnet run --project tools/Runesvaner.PublicApiBaseline/Runesvaner.PublicApiBaseline.csproj -c Release -- --check api`
- **Intentional change:** run the same command with `--write api`, review the diff, and bump the version when the change breaks callers.

The tool reflects over the built assemblies (types, base types, interfaces, constructors, public and protected
members) and writes a stable, sorted text surface. It does not inspect attributes, default parameter values, or
method bodies; behavioural changes belong in tests and `docs/`.
