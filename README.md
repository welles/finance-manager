# Finance Manager

Self-hosted web app that collects the transactions of my C24 account and analyses and monitors them with the help of
Claude. Blazor (.NET 10) with MudBlazor, usable on desktop and phone, installable as a PWA.

## Architecture

- **Blazor Web App**, interactive server rendering: secrets (bank and Claude API keys) never leave the server.
- **MudBlazor** UI, German, responsive (drawer on desktop, overlay menu on phones), light/dark following the system.
- **PWA**: manifest, icons and a service worker (offline page, Web Push; data needs the server).
- **SQLite** (EF Core) in the volume `/data`, Data Protection keys in `/data/keys`.
- **Background jobs** (`BackgroundService`): bank sync, categorisation, reports, alerts.
- **Bank access** through [Enable Banking](https://enablebanking.com/) (PSD2 account information; C24 has no FinTS):
  consent at C24 for up to 180 days, sync every six hours (banks allow about four background fetches a day).
- **Claude API** (official `Anthropic` .NET SDK) for categorisation, analyses and a chat about the finances.
- **Notifications** via Web Push (RFC 8030/8291/8292, implemented with .NET's own crypto): every browser that
  enables them in the settings gets a push; the VAPID key is generated on first use and kept in the database. All
  messages also stay in the app (*Mitteilungen*).
- **Auth**: Cloudflare Access in front (cloudflared), the app checks the `Cf-Access-Jwt-Assertion` JWT itself.
- **Deployment**: CI publishes `ghcr.io/welles/finance-manager:sha-<short commit>`, run as the stack `finance_manager` of
  [welles/nixos-config](https://github.com/welles/nixos-config).

## Roadmap

- [x] **Phase 0 – Foundation**: solution, MudBlazor layout, PWA, Cloudflare Access, Dockerfile, CI
- [x] **Phase 1 – Automatic sync**: accounts and transactions in SQLite, Enable Banking consent flow, sync every six
      hours with deduplication and pending transactions, balance, monthly totals and searchable transaction list
      (the CSV import was dropped)
- [x] **Own accounts**: every C24 pocket as an account with its own name and kind (Girokonto, Pocket, Tagesgeld set
      apart), total of all balances, filter by account; transfers between own accounts are recognised by IBAN (also
      one the user enters, or the account number of an account without IBAN) or as matching debit and credit within
      three days, and count neither as income nor as expenses
- [x] **Phase 2 – Reminders**: Web Push 14, 7, 3 and 1 days before the consent ends, when it has ended, and when the
      sync has been failing for a day
- [x] **Phase 3 – AI categorisation**: editable German categories; after every sync rules sort first, the rest goes
      to Claude (Opus 5.5, low effort, structured output limited to the category names, server-side refusal fallback)
      with only amount, counterparty, purpose and booking kind; a correction can become a rule for that counterparty
      and direction; recurring payments (monthly to yearly, price increases) are found without AI on *Fixkosten*, each with a
      page of its own: cost, next date and its bookings
- [x] **Phase 4 – Dashboard**: one month filter for everything; stat tiles (total today, income, expenses, net vs the
      month before); balance history worked back from today's balances through the bookings; spending by category
      (refunds subtracted, 3-month average); monthly budgets per category as meters; 12-month income vs expenses.
      Charts are plain HTML/SVG (labels keep their size on phones), with hover/focus tooltips, a table view each and
      selected dark colours; transfers between own accounts are left out everywhere
- [x] **Start date** (settings): earlier bookings are not listed, summed up or sorted by Claude; they stay stored, so
      transfers, recurring payments and unusual amounts are still recognised with the history (a recurring payment's last
      date or former price, also in the chat and the report, and the comparison in an alert may lie before it)
- [x] **Readable names**: after every sync Claude names who a booking was with (one counterparty for all spellings and
      IBANs, e.g. all EDEKA markets; the merchant behind PayPal and the like) and what for, and what a recurring payment
      is for. Known spellings get their counterparty at once, Claude then adds the purpose. The bank's
      texts stay stored and searchable, rules and detections work on them (alerts also compare all spellings of a
      counterparty); corrections (booking dialog, *Fixkosten*) are never overwritten
- [x] **Review page** (/review): what Claude was not sure about (names, spellings joined to one counterparty, categories,
      more precise names of recurring payments) with its best guess, which counts until answered. One question per
      spelling; the answer also goes for future bookings, except behind payment services and, for categories, where
      the counterparty's bookings are of several kinds. Each card sets the bank's data apart from Claude's guess. The menu shows how many are open, nothing is pushed
- [x] **Counterparties** (/counterparties): every company and person with expenses, income, number of bookings and the last
      one (search, period, order), and a page each with averages, 12 months, categories, recurring payments, all bookings
      and the bank's spellings and IBANs. Renaming, joining two and keeping a spelling apart also go for future bookings;
      a former name leads to the present one, should Claude answer it again
- [x] **Pictograms**: Claude draws simple SVG icons for categories, companies and what bookings and recurring payments were
      for (one per motif, shared by all bookings with it, e.g. "Zugticket"; without a motif of its own a booking shows its
      company's), persons get initials. In the background, at most `Anthropic__PicturesPerDay` a day, categories first;
      only basic shapes pass the sanitiser. Any picture can be drawn anew; Claude gets names of companies and categories,
      purposes with IBANs masked, never the names of persons as the counterparty
- [x] **Phase 5 – Monitoring and assistant**: push alerts after every sync for new bookings only, each switchable in the
      settings (done: unusual amounts or a large first payment, budgets at 80 % and 100 %, price increases, possible
      duplicate debits); monthly report from the 3rd on (after a sync that day, once the month is sorted): Claude writes
      a short look back from the figures (totals, categories against their average and budget, top counterparties,
      largest expenses, price increases; no IBANs or purposes), pushed with its headline, page /reports with the figures
      and older months on request; chat (page /chat): Claude answers questions with read-only tools run on the server
      (search bookings, totals by category/counterparty/month, accounts, categories, recurring payments), up to 12
      tool rounds per question, the conversation kept for the open page only; IBANs never leave the server (masked in
      purposes)

Privacy: transaction data stays on the server; Claude only gets what a task needs (purpose, amount, counterparty), with
IBANs shortened. Push messages pass the browser vendor's push service (FCM for Chrome on Android) end-to-end
encrypted.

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
| `Anthropic__ApiKey` | Claude API key for the categorisation and the monthly report; without it only rules sort and reports have figures only |
| `Anthropic__Model` | default `claude-opus-5-5` |
| `Anthropic__ReportEffort` | effort for the monthly report, default `medium` (categorisation: `Anthropic__Effort`, default `low`) |
| `Anthropic__PicturesPerDay` | drawings of pictograms a day, default 50; 0 for none |
| `Anthropic__PictureEffort` | effort for the pictograms, default `medium` |
| `Anthropic__ChatEffort` | effort for the chat, default `medium` |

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
