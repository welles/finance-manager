# Finance Manager

Self-hosted web app that collects the transactions of my C24 account and analyses and monitors them with the help of
Claude. Blazor (.NET 10) with MudBlazor, usable on desktop and phone, installable as a PWA.

## Architecture

- **Blazor Web App**, interactive server rendering: secrets (bank and Claude API keys) never leave the server.
- **MudBlazor** UI, German, responsive (drawer on desktop, overlay menu on phones), light/dark following the system.
- **PWA**: manifest, icons and a minimal service worker (offline page; data needs the server).
- **SQLite** (EF Core) in the volume `/data`, Data Protection keys in `/data/keys`.
- **Background jobs** (`BackgroundService`): bank sync, categorisation, reports, alerts.
- **Bank access** through [Enable Banking](https://enablebanking.com/) (PSD2 account information; C24 has no FinTS), CSV
  import as fallback and for history.
- **Claude API** (official `Anthropic` .NET SDK) for categorisation, analyses and a chat about the finances.
- **Notifications** via ntfy.
- **Auth**: Cloudflare Access in front (cloudflared), the app checks the `Cf-Access-Jwt-Assertion` JWT itself.
- **Deployment**: CI publishes `ghcr.io/welles/finance-manager:sha-<commit>`, run as the stack `finance_manager` of
  [welles/nixos-config](https://github.com/welles/nixos-config).

## Roadmap

- [x] **Phase 0 – Foundation**: solution, MudBlazor layout, PWA, Cloudflare Access, Dockerfile, CI
- [ ] **Phase 1 – Data**: accounts and transactions in SQLite, C24 CSV import, transaction list with search and filters
- [ ] **Phase 2 – Automatic sync**: Enable Banking consent flow, scheduled sync with deduplication, reminder before the
      consent expires
- [ ] **Phase 3 – AI categorisation**: Claude categorises new transactions, corrections become rules, recurring
      payments and subscriptions are detected
- [ ] **Phase 4 – Dashboard**: balance history, spending by category, month comparison, budgets
- [ ] **Phase 5 – Monitoring and assistant**: ntfy alerts (unusual transactions, budgets, price increases, duplicate
      debits), monthly report, chat with tool use over the data

Privacy: transaction data stays on the server; Claude only gets what a task needs (purpose, amount, counterparty), with
IBANs shortened.

## Development

```sh
nix develop                                         # .NET 10 SDK
dotnet run --project src/FinanceManager.Web         # http://localhost:5180, Cloudflare Access disabled
dotnet test --solution FinanceManager.slnx
```

## Configuration

| Variable | Purpose |
| --- | --- |
| `CloudflareAccess__TeamDomain` | e.g. `myteam.cloudflareaccess.com` |
| `CloudflareAccess__Audience` | AUD tag of the Access application |
| `CloudflareAccess__Enabled` | `false` only for local development |
| `FinanceManager__DataProtectionKeysPath` | default `/data/keys` |
