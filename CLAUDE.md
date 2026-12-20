# Finance Manager

See README.md for architecture and roadmap.

- Build and test in the dev shell: `nix develop -c dotnet build FinanceManager.slnx`,
  `nix develop -c dotnet test --solution FinanceManager.slnx`.
- Warnings are errors; package versions live in `Directory.Packages.props` (central package management).
- The UI is German; code, comments and commit messages are English.
- Commits: compact, conventional commit messages without scope (`feat: …`, `fix: …`, `chore: …`, `ci: …`, `docs: …`).
- Every feature comes with tests against the real server (`tests/FinanceManager.Tests/TestServer.cs`).
