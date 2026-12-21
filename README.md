# Finance Manager

Self-hosted web app that collects the transactions of my C24 account and analyses and monitors them with the help of
Claude. Blazor (.NET 10) with MudBlazor, usable on desktop and phone, installable as a PWA.

## Architecture

- **Blazor Web App**, interactive server rendering: secrets (bank and Claude API keys) never leave the server.
- **MudBlazor** UI, German, responsive (drawer on desktop, overlay menu on phones), light/dark following the system.
- **PWA**: manifest, icons and a minimal service worker (offline page; data needs the server).
- **SQLite** (EF Core) in the volume `/data`, Data Protection keys in `/data/keys`.
- **Background jobs** (`BackgroundService`): bank sync, categorisation, reports, alerts.
- **Bank access** through [Enable Banking](https://enablebanking.com/) (PSD2 account information; C24 has no FinTS):
  consent at C24 for up to 180 days, sync every six hours (banks allow about four background fetches a day).
- **Claude API** (official `Anthropic` .NET SDK) for categorisation, analyses and a chat about the finances.
- **Notifications** via ntfy.
- **Auth**: Cloudflare Access in front (cloudflared), the app checks the `Cf-Access-Jwt-Assertion` JWT itself.
- **Deployment**: CI publishes `ghcr.io/welles/finance-manager:sha-<short commit>`, run as the stack `finance_manager` of
  [welles/nixos-config](https://github.com/welles/nixos-config).

## Roadmap

- [x] **Phase 0 – Foundation**: solution, MudBlazor layout, PWA, Cloudflare Access, Dockerfile, CI
- [x] **Phase 1 – Automatic sync**: accounts and transactions in SQLite, Enable Banking consent flow, sync every six
      hours with deduplication and pending transactions, balance, monthly totals and searchable transaction list
      (the CSV import was dropped)
- [ ] **Phase 2 – Reminders**: ntfy before the consent expires and when a sync keeps failing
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
| `ConnectionStrings__Default` | default `Data Source=/data/finance-manager.db` |
| `EnableBanking__ApplicationId` | application id from the Enable Banking control panel |
| `EnableBanking__PrivateKeyPath` | the application's private key (PEM); or `EnableBanking__PrivateKey` with the PEM itself |
| `EnableBanking__AspspName` | exact bank name at Enable Banking; default: the German bank whose name contains "C24" |
| `FinanceManager__Sync__Interval` | default `06:00:00` |
| `FinanceManager__Sync__InitialDays` | how far back the first sync reaches, default `730` |

## Enable Banking setup

1. Sign in at [enablebanking.com](https://enablebanking.com/sign-in/) and add a **production** application in the
   control panel ([Applications](https://enablebanking.com/cp/applications)), letting it generate the key in the
   browser (or upload a self-signed certificate of your own RSA key). Redirect URL:
   `https://<app host>/bank/callback`.
2. Activate it with **"Activate by linking accounts"** and link the C24 account: the application then runs in
   restricted mode, which only returns the linked accounts and is meant for personal, non-commercial use.
3. Give the app the application id and the private key (see above).
4. In the app: *Einstellungen → Mit C24 verbinden*. The login happens at C24; afterwards the first sync fetches up to
   two years (as far as C24 gives). Renew the connection before the consent ends (shown in the settings).
