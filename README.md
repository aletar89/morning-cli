# Morning CLI (Green Invoice)

An unofficial Windows CLI that handles authentication and forwards HTTP requests to Morning's production API.

## Setup

On Windows, run [setup.ps1](./setup.ps1) once in your own PowerShell terminal from the repository root. Approve the administrator prompt and enter the business API key ID and secret in the two hidden prompts. Repeat to rotate the key. Keep credentials out of chat, command arguments and the repo. [Morning key creation](https://www.greeninvoice.co.il/help-center/generating-api-key/)

```powershell
powershell.exe -NoProfile -File .\setup.ps1
```

## Optional Codex skill

The [Morning skill](./skills/morning/SKILL.md) guides Codex through document searches, receipt reconciliation, PDF downloads and previews. To use it across projects, copy the `skills/morning` folder into `~/.agents/skills/` and invoke `$morning`. The skill defaults to lookups. The service still allows writes with the API key's permissions.

## Usage

Run the [CLI](./Morning.cs) as the Windows user who launched setup. Applications and agents need access to the local named pipe.

```powershell
& 'C:\Program Files\MorningCli\morning.exe' status
'{"page":1,"pageSize":5}' | & 'C:\Program Files\MorningCli\morning.exe' POST /documents/search -
& 'C:\Program Files\MorningCli\morning.exe' GET /documents/types
```

Use `morning.exe --help` for the [live Morning API docs](https://developers.morning.co/). Consult the [OpenAPI specification](https://developers.morning.co/docs/openapi.bundled.json) for methods, paths and payloads. Pass the method, path with query string relative to `https://api.greeninvoice.co.il/api/v1`, and optional JSON as an argument or UTF-8 stdin with `-`. Full HTTPS URLs on `api.greeninvoice.co.il` and `api.morning.co` also work. Public requests to `cache.greeninvoice.co.il` omit authentication.

Requests run immediately in production. For invoices, `POST /documents/preview` previews a document and `POST /documents` issues it. If a write times out, check Morning before resubmitting to avoid duplicates.

The `MorningCli` Windows service runs under its own virtual account and starts at boot. It stores a machine-encrypted credential file in an access-controlled directory and keeps the token in memory. Programs running as the configured user can perform reads and writes with the key's permissions. Local administrators can access the credentials.
