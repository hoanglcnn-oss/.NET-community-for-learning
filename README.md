# CRM Community (Standalone .NET MVP)

Standalone internal social network prototype built with `.NET 10` (ASP.NET Core MVC), SQL Server + EF Core, and application-mediated private binary storage. Designed to run independently first and remain integrable with an internal CRM later.

## Quickstart (Local Development)

1. Start SQL Server via Docker:
   ```powershell
   docker compose up -d
   ```
2. Copy the example development config (never commit real secrets):
   ```powershell
   Copy-Item src/CrmCommunity.Web/appsettings.Development.json.example src/CrmCommunity.Web/appsettings.Development.json
   ```
3. Run the web application (auto-migrates and seeds demo accounts/groups in `Development`):
   ```powershell
   dotnet run --project src/CrmCommunity.Web
   ```
4. Verify health endpoint: `GET /health`

### Seeded Demo Accounts (Development Only)

All demo accounts use password `DemoUser!2026`:
- `owner@demo.local` (Owner of `Sales Playbook` and `Company Announcements`)
- `member@demo.local` (Member of both groups)
- `outsider@demo.local` (Member of `Company Announcements` only; no access to `Sales Playbook`)

## Architecture & CRM Integration Seams

- **Single Web Project + Feature Folders**: Avoids multi-assembly overhead while keeping clean logical boundaries.
- **Dedicated SQL Schema (`community`)**: Prevents table/constraint collisions if merged into an existing CRM database later.
- **3 Thin Seams**:
  1. `ICurrentUser` + `CommunityUser.ExternalIdentityId` (filtered unique index where not null)
  2. `IFileStorage` (`LocalDiskFileStorage` outside `wwwroot`, swappable to NAS/Object Storage)
  3. `IGroupAuthorizationService` (live membership & soft-delete authorization check on every protected request)

## Build & Test

```powershell
dotnet build
dotnet test
```
