# InventoryPro — Complete System Reference

> **Senior Engineer's Note:** This document is designed as a mentoring reference.
> Every decision has a "why" — not just a "what". Read the explanations, not just the code.

---

## 1. High-Level Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│                        AZURE CLOUD                              │
│                                                                 │
│  ┌──────────────┐    ┌──────────────────┐   ┌───────────────┐  │
│  │  GitHub      │───▶│  Azure App       │──▶│  Azure SQL    │  │
│  │  Actions CI  │    │  Service (API)   │   │  Database     │  │
│  └──────────────┘    └────────┬─────────┘   └───────────────┘  │
│                               │                                 │
│                       ┌───────▼──────────┐                      │
│                       │  Azure Key Vault │                      │
│                       │  (secrets)       │                      │
│                       └──────────────────┘                      │
└─────────────────────────────────────────────────────────────────┘

HTTP Request Flow:
Client → [JWT Auth] → GlobalExceptionMiddleware → Controller
       → Service (business logic)
       → Repository (data access)
       → EF Core → Azure SQL
```

---

## 2. Folder Structure

```
InventoryPro/
├── src/
│   ├── InventoryPro.Core/               ← Domain layer (no dependencies)
│   │   ├── Entities/
│   │   │   ├── User.cs
│   │   │   └── Entities.cs              (Category, Asset, Transaction)
│   │   ├── Enums/
│   │   │   └── Enums.cs                 (UserRole, AssetStatus, TransactionType)
│   │   ├── DTOs/
│   │   │   └── DTOs.cs                  (all request/response/pagination types)
│   │   └── Interfaces/
│   │       └── Interfaces.cs            (IAssetRepository, IAssetService, etc.)
│   │
│   ├── InventoryPro.Infrastructure/     ← Data access + services
│   │   ├── Data/
│   │   │   └── AppDbContext.cs          (EF Core, fluent config, seed data)
│   │   ├── Repositories/
│   │   │   └── Repositories.cs          (AssetRepo, UserRepo, CategoryRepo, TxRepo)
│   │   └── Services/
│   │       └── Services.cs              (AssetService, AuthService, ReportService)
│   │
│   └── InventoryPro.API/                ← Presentation layer
│       ├── Controllers/
│       │   └── Controllers.cs           (Auth, Assets, Reports)
│       ├── Middleware/
│       │   └── GlobalExceptionMiddleware.cs
│       ├── Program.cs                   (DI, middleware pipeline, Serilog, Swagger)
│       ├── appsettings.json
│       └── Dockerfile
│
├── tests/
│   └── InventoryPro.Tests/
│       └── Services/
│           └── AssetServiceTests.cs     (xUnit + Moq, 10 tests)
│
├── .github/
│   └── workflows/
│       └── ci.yml                       (Build + Test on push/PR)
│
├── InventoryPro.postman_collection.json
└── README.md
```

**Why this structure?**
- `Core` has zero external dependencies — it's the heart of your domain
- `Infrastructure` depends on Core (upward dependency = bad; this is correct)
- `API` depends on both — it's the composition root
- Tests depend on Core + Infrastructure, but NOT on API (no HTTP in unit tests)

---

## 3. Database Schema

### Tables and Relationships

```sql
-- Users (no FK dependencies)
Users (
    Id           INT IDENTITY PK,
    Name         NVARCHAR(150)   NOT NULL,
    Email        NVARCHAR(256)   NOT NULL UNIQUE,
    PasswordHash NVARCHAR(MAX)   NOT NULL,
    Role         INT             NOT NULL DEFAULT 1  -- 0=Admin, 1=Manager
)

-- Categories (no FK dependencies)
Categories (
    Id   INT IDENTITY PK,
    Name NVARCHAR(100) NOT NULL UNIQUE
)

-- Assets (depends on Categories, optionally Users)
Assets (
    Id           INT IDENTITY PK,
    Name         NVARCHAR(200) NOT NULL,
    CategoryId   INT           NOT NULL FK → Categories(Id),
    Status       INT           NOT NULL DEFAULT 0,  -- 0=Available, 1=Assigned...
    AssignedToId INT           NULL     FK → Users(Id) ON DELETE SET NULL
)
-- Indexes:
CREATE INDEX IX_Assets_Status     ON Assets(Status)
CREATE INDEX IX_Assets_CategoryId ON Assets(CategoryId)

-- Transactions (depends on Assets + Users, immutable audit log)
Transactions (
    Id        INT IDENTITY PK,
    AssetId   INT              NOT NULL FK → Assets(Id) ON DELETE CASCADE,
    UserId    INT              NOT NULL FK → Users(Id)  ON DELETE RESTRICT,
    Type      INT              NOT NULL,  -- 0=Assign, 1=Return
    Timestamp DATETIMEOFFSET   NOT NULL
)
```

### Normalization (3NF)

**1NF** — All columns are atomic; no repeating groups.

**2NF** — No partial dependencies (all non-key columns depend on the entire PK).

**3NF** — No transitive dependencies. CategoryName is in Categories, not in Assets. UserName is in Users, not in Transactions. This means renaming a category updates one row, not thousands.

### Joins in Reporting

The summary report uses three implicit joins:
```sql
-- Assets → Categories (always required, status filter)
-- Transactions → Assets (to show asset name in history)
-- Transactions → Users  (to show user name in history)

SELECT c.Name, COUNT(a.Id)
FROM Assets a
INNER JOIN Categories c ON a.CategoryId = c.Id
GROUP BY c.Name

SELECT t.*, a.Name AS AssetName, u.Name AS UserName
FROM Transactions t
INNER JOIN Assets a ON t.AssetId = a.Id
INNER JOIN Users  u ON t.UserId  = u.Id
ORDER BY t.Timestamp DESC
```

---

## 4. API Design

### Auth
```
POST /api/auth/login
Body: { "email": "...", "password": "..." }
Response 200: { "token": "eyJ...", "email": "...", "role": "Admin", "expiresAt": "..." }
Response 401: { "message": "Invalid email or password." }
```

### Assets
```
GET  /api/assets?page=1&pageSize=10&categoryId=1&status=0
     → 200 PagedResult<AssetDto>

POST /api/assets              [Admin]
     Body: { "name": "Dell XPS", "categoryId": 1 }
     → 201 AssetDto

PUT  /api/assets/{id}         [Admin]
     Body: { "name": "...", "status": 2 }
     → 200 AssetDto | 404

DELETE /api/assets/{id}       [Admin]
     → 204 | 400 (if assigned) | 404

POST /api/assets/{id}/assign  [Admin, Manager]
     Body: { "userId": 5 }
     → 200 AssetDto (status=Assigned)

POST /api/assets/{id}/return  [Admin, Manager]
     Body: { "userId": 5 }
     → 200 AssetDto (status=Available)
```

### Reports
```
GET /api/reports/summary
    → 200 {
        totalAssets, availableAssets, assignedAssets,
        byCategory: [{ categoryName, count }],
        recentTransactions: [{ id, assetName, userName, type, timestamp }]
      }
```

### Status Codes Used
- `200 OK` — successful read/update
- `201 Created` — successful create (includes Location header)
- `204 No Content` — successful delete
- `400 Bad Request` — validation error or business rule violation
- `401 Unauthorized` — missing or invalid JWT
- `403 Forbidden` — authenticated but wrong role
- `404 Not Found` — resource doesn't exist
- `500 Internal Server Error` — unexpected server fault

---

## 5. JWT Authentication

### How It Works

```
1. Client sends POST /api/auth/login with credentials
2. AuthService verifies BCrypt hash (never compare plaintext passwords!)
3. On success, generates JWT with claims: sub (userId), email, role, jti (unique ID)
4. Client stores token, sends as: Authorization: Bearer <token>
5. ASP.NET JWT middleware validates signature, expiry, issuer, audience
6. [Authorize(Roles = "Admin")] attributes check the role claim
```

### Key Settings (appsettings.json)
```json
"Jwt": {
  "Key": "CHANGE_THIS_TO_A_32+_CHAR_RANDOM_SECRET",
  "Issuer": "InventoryProAPI",
  "Audience": "InventoryProClients",
  "ExpiryMinutes": "60"
}
```

**Production rule:** Never hardcode the JWT key. Use Azure Key Vault.

---

## 6. Serilog Logging

### Log Levels Used
- `LogInformation` — Asset created, user logged in, asset assigned
- `LogWarning` — Failed login attempt, JWT validation failure
- `LogError` — Unhandled exceptions (with full stack trace)
- `LogDebug` — Cache hit/miss (verbose, disabled in production)

### Output
- **Console**: Colored, human-readable for local dev
- **File**: Daily rolling files in `logs/inventorypro-YYYYMMDD.log`

### Sample Log Output
```
[10:23:15 INF] InventoryPro.Infrastructure.Services.AssetService: Asset created: 42 - Dell XPS 15
[10:23:18 WRN] InventoryPro.Infrastructure.Services.AuthService: Failed login attempt for email: hacker@evil.com
[10:23:20 INF] InventoryPro.API.Program: HTTP POST /api/assets responded 201 in 42.3 ms
```

---

## 7. Engineering Best Practices Implemented

| Practice | Implementation |
|---|---|
| Async/await everywhere | All repository and service methods are `Task<T>` |
| Input validation | Data Annotations on DTOs; ASP.NET auto-returns 400 |
| Global exception handling | `GlobalExceptionMiddleware` wraps entire pipeline |
| Structured logging | Serilog with `{PropertyName}` placeholders (not string concat) |
| Pagination | `PagedResult<T>` with skip/take in repository layer |
| In-memory caching | Report summary cached 2 min via `IMemoryCache` |
| No N+1 queries | `.Include()` on all navigation properties in single queries |
| Repository pattern | Controllers → Services → Repositories → EF Core |
| DTOs for I/O | Entities never exposed directly; DTOs control the API surface |
| Role-based auth | `[Authorize(Roles = "Admin")]` on mutating endpoints |

---

## 8. Azure Deployment — Step by Step

### Prerequisites
- Azure CLI installed (`az --version`)
- Azure account with active subscription

### Step 1: Create Resource Group
```bash
az group create \
  --name rg-inventorypro-prod \
  --location eastus
```

### Step 2: Create Azure SQL Server + Database
```bash
# Create the SQL server
az sql server create \
  --name sql-inventorypro \
  --resource-group rg-inventorypro-prod \
  --location eastus \
  --admin-user sqladmin \
  --admin-password "YourStr0ngPassword!"

# Allow Azure services to connect
az sql server firewall-rule create \
  --resource-group rg-inventorypro-prod \
  --server sql-inventorypro \
  --name AllowAzureServices \
  --start-ip-address 0.0.0.0 \
  --end-ip-address 0.0.0.0

# Create the database (S1 = ~$30/month, good for prod start)
az sql db create \
  --resource-group rg-inventorypro-prod \
  --server sql-inventorypro \
  --name InventoryProDb \
  --service-objective S1
```

### Step 3: Create App Service Plan + Web App
```bash
# App Service Plan (B1 = ~$13/month)
az appservice plan create \
  --name asp-inventorypro \
  --resource-group rg-inventorypro-prod \
  --sku B1 \
  --is-linux

# Create the Web App
az webapp create \
  --resource-group rg-inventorypro-prod \
  --plan asp-inventorypro \
  --name app-inventorypro \
  --runtime "DOTNET|8.0"
```

### Step 4: Configure Connection String + JWT Key
```bash
# Get the SQL connection string from Azure Portal (under your DB → Connection strings)
# Then set it as an App Setting (takes priority over appsettings.json)

az webapp config connection-string set \
  --resource-group rg-inventorypro-prod \
  --name app-inventorypro \
  --connection-string-type SQLAzure \
  --settings DefaultConnection="Server=sql-inventorypro.database.windows.net;Database=InventoryProDb;User Id=sqladmin;Password=YourStr0ngPassword!;"

# Set JWT key as app setting
az webapp config appsettings set \
  --resource-group rg-inventorypro-prod \
  --name app-inventorypro \
  --settings "Jwt__Key=YourProductionJwtSecretHere_32CharMin"
```

### Step 5: Deploy
```bash
# Option A: Deploy from GitHub (recommended — use GitHub Actions)
# Option B: Manual ZIP deploy
dotnet publish src/InventoryPro.API -c Release -o ./publish
cd ./publish && zip -r ../deploy.zip .
az webapp deployment source config-zip \
  --resource-group rg-inventorypro-prod \
  --name app-inventorypro \
  --src ../deploy.zip
```

### Step 6: Run EF Migrations
```bash
# Install EF tools if not already
dotnet tool install --global dotnet-ef

# Run migrations against Azure SQL
dotnet ef database update \
  --project src/InventoryPro.Infrastructure \
  --startup-project src/InventoryPro.API \
  --connection "Server=sql-inventorypro.database.windows.net;..."
```

### Optional: Azure Key Vault
```bash
# Create Key Vault
az keyvault create \
  --name kv-inventorypro \
  --resource-group rg-inventorypro-prod \
  --location eastus

# Store JWT key securely
az keyvault secret set \
  --vault-name kv-inventorypro \
  --name "Jwt--Key" \
  --value "YourProductionJwtSecret"

# Enable Managed Identity on App Service (no credentials needed!)
az webapp identity assign \
  --resource-group rg-inventorypro-prod \
  --name app-inventorypro

# Grant App Service access to Key Vault
az keyvault set-policy \
  --name kv-inventorypro \
  --object-id <managed-identity-object-id> \
  --secret-permissions get list

# Add Key Vault config in Program.cs:
# builder.Configuration.AddAzureKeyVault(
#     new Uri("https://kv-inventorypro.vault.azure.net/"),
#     new DefaultAzureCredential());
```

---

## 9. Running Locally

```bash
# 1. Set up LocalDB (included with VS / VS Build Tools)
# 2. Update appsettings.json with your local connection string

# 3. Run migrations
dotnet ef database update \
  --project src/InventoryPro.Infrastructure \
  --startup-project src/InventoryPro.API

# 4. Start the API
dotnet run --project src/InventoryPro.API

# 5. Open Swagger UI
open https://localhost:7000

# 6. Run tests
dotnet test tests/InventoryPro.Tests
```

---

## 10. Adding a New Feature (Junior Dev Guide)

Here's the pattern to follow every time:

1. **Add entity** to `Core/Entities/` if needed
2. **Add/update DTO** in `Core/DTOs/DTOs.cs`
3. **Add interface** to `Core/Interfaces/Interfaces.cs`
4. **Update DbContext** (`Infrastructure/Data/AppDbContext.cs`) and add migration
5. **Implement repository** in `Infrastructure/Repositories/`
6. **Implement service** in `Infrastructure/Services/`
7. **Add controller** (or endpoint) in `API/Controllers/`
8. **Register in DI** in `Program.cs`
9. **Write unit tests** in `tests/InventoryPro.Tests/`

Never skip step 9. Tests are how you know future changes don't break today's work.

---

## 11. Security Checklist

- [x] Passwords stored as BCrypt hashes (cost factor 12)
- [x] JWT signed with HMAC-SHA256, 1-hour expiry
- [x] Role-based authorization on all mutating endpoints
- [x] Input validation via Data Annotations (400 on failure)
- [x] Global exception handler prevents stack trace leakage
- [x] HTTPS enforced (`UseHttpsRedirection`)
- [x] Docker container runs as non-root user
- [ ] Rate limiting (add `AspNetCoreRateLimit` package for production)
- [ ] Azure SQL firewall restricted to App Service IP
- [ ] Secrets in Key Vault (not appsettings.json) in production
