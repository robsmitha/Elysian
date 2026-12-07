# Elysian: .NET 8 → .NET 10 upgrade evaluation

*Evaluated 6 December 2026 against `fix/rls-sql-test-template` at `64fc3ab`. Read-only: the only file written in the repo is this one. Trial upgrades were run on throwaway copies (`git archive HEAD`) outside the repo, with a separate NuGet packages folder, so nothing was cached under `~/.nuget/packages/elysian`.*

## 0. Deployed (7 Dec 2026, 04:21–04:30 UTC)

- **Elysian 0.0.121 is released:**
  - `master` at `00a9b4f` includes `fix/rls-sql-test-template`.
  - CI on SDK 10.0.404: 2371 / 2371 tests.
  - The Release run published the package.
- **The host is on `main` at `d117f37`.** The deploy run passed tests, publish and deploy at 04:21. The runtime was switched to `dotnet-isolated 10.0` at 04:29 with `az functionapp runtime config set` (no Bicep apply).
- **Before the deploy:** the owner's connect-only check against the production Azure SQL database with SqlClient 7.1.2 returned OK.
- **No outage.** The new build served from 04:22:32 (EF Core 10 parameter names in the SQL logs), even on the 8.0 image. The app restarted on 10.0 at 04:30:01. Since the deploy:
  - 0 failed requests and 0 exceptions.
  - Timers, queue jobs and the public APIs through the edge all succeed.
  - The one "Unable to create client for AzureWebJobsStorage" health warning at start-up also appeared three times on .NET 8 earlier that night, so it predates the upgrade.
- **Nothing left over.** `Auth__PlatformAdminSubjects__0` looked hand-set at first, but `main.bicep` already makes it from its `platformAdminSubjects` parameter, with the same subject, so a Bicep apply keeps it.

## 0a. Implementation status (6 Dec 2026, before the deploy)

Steps 1–8 and 10–12 of §7 are done on `feature/net10` in both repos. elysian-platform's is a worktree at `..\elysian-platform-net10`, so the main checkout is untouched. Nothing is committed, pushed or tagged.

- **Elysian** (off `master` at `9275b66`): build 0 errors. Tests **2370 / 2371**. The one failure is `RowLevelSecuritySqlTests.A_tenant_created_by_the_platform_is_complete_and_visible_only_to_itself`, which **fails on master on .NET 8 too**. Its fix is the unmerged branch `fix/rls-sql-test-template` (`64fc3ab`, test-only). With that patch applied, the SQL tests are **40 / 40 on .NET 10**. Merge that branch first; the trials in this report were run on it.
- **New guards** in `tests/Elysian.Tests/Platforms/TenantModelTests.cs`:
  - `TenantId` stays 64 characters wide.
  - The model has no change without a migration.
  - The tenant store answers nothing for an unknown tenant.
  - Seeing deleted rows still stays inside the tenant.
  
  The first two were checked by removing the pin: both fail without it.
- **Host** (local package `0.0.121-local.1`): 0 errors, **153 / 153**. Under `func start` (Core Tools 4.139.0) the .NET 10 worker starts and lists all functions. Requests return the right status codes: unknown tenant **404**, not signed in **401**, module off **403**, invalid contact form **400** with messages per field, no tenant **404**.
- **Whole platform run locally** (`npm run dev` from the worktree, signed in as a platform admin). Nothing failed in the host: **63 function runs succeeded, 0 failed**, and no failed database commands. Pages checked:
  - The site list; a cloud site's home, photos, bookings and client galleries, including a gallery's sets, favorites, comments and privacy.
  - The public site (home, portfolio, contact) and a public client gallery, through the sites Worker.
  - The platform pages: overview, sites, billing, and plans, which read from the Stripe sandbox.
  
  Two timer triggers (`QueueDeliverySweep`, `QueueSiteOrderSweep`) and two queue triggers (`RunTenantJob`) fired and succeeded. Not exercised: a blob trigger, or anything that writes (uploads, saves, sign-up, Stripe webhooks).
- **Found by the local run:** the worker now checks at start-up that every registered service can be built. The host never called `AddUserManagementFeatures`, but MediatR registers the UserManagement handlers anyway, so start-up failed. Fixed in `functions/Program.cs` by registering it, which matches the host's "every feature is registered" rule. Its Graph credential only throws when first used.
- **Pre-existing, not from the upgrade:** error bodies are JSON encoded twice (`"{\"error\":…}"`). `ExceptionHandlingMiddleware` serializes with Newtonsoft, then `WriteAsJsonAsync` encodes that string again. The call did the same before; only the status-code argument was removed.

## 1. Summary

| | |
|---|---|
| **Effort** | **M.** About a day of code changes across both repos, plus a careful verification pass and one coordinated deploy. |
| **Risk** | **Medium.** The framework and EF Core moves are low-risk; the tests prove it. The risk is in **Finbuckle.MultiTenant 7 → 10**, the library that scopes every tenant query. It is a major-version jump with two silent traps, both found and fixed in the trial (§4.1). |
| **Hard blockers** | **None.** Every required package has a .NET 10 version, and the whole upgrade was built and tested end to end in a trial (§3). |
| **Urgency** | .NET 8 left support on **10 Nov 2026**, so production is already running an unsupported runtime. .NET 10 is LTS until **14 Nov 2028**. |

Proven by trial builds:

| Trial (scratch copy) | Changes | Build | Tests |
|---|---|---|---|
| **Baseline**: net8.0 as-is | none | 0 errors, 529 warnings | **2367 / 2367**. With `ELYSIAN_TEST_SQL` on LocalDB, the 40 SQL Server tests pass too (**40 / 40**). |
| **A**: net10.0 + EF Core 10, Finbuckle 7 kept | TFM, EF 10.0.15, Azure.Identity 1.21.0, Test.Sdk 18.12.0 | 0 errors | **2367 / 2367**, including all 40 SQL tests on LocalDB |
| **B**: A + Finbuckle 10.2.0 | namespaces, 3 API renames, test constructor fix, **named soft-delete filter**, **`TenantId` pinned to 64** | 0 errors | **2366 / 2367**. The one failure is a flaky concurrency test that passes 4/4 on rerun (§6). |
| **Host**: elysian-platform on trial B package | net10.0, Worker 2.52.0, `Azure.Functions.Sdk` 1.1.0, 6 code fixes | 0 errors | **153 / 153**; `dotnet publish -c Release` succeeds |
| **C**: B + MediatR 15.0.0 | `src` unchanged; 9 test fakes take the new `CancellationToken` argument (§4.5) | 0 errors | **2367 / 2367**, including all 40 SQL tests on LocalDB |
| **D**: C + Microsoft.Data.SqlClient 7.1.2 | one `PackageReference` | 0 errors | **2367 / 2367** (40 SQL); host **153 / 153**; host publish **85 MB** (148 MB without it) |
| **E**: D + Resend 0.29.0 | one version | 0 errors, **no NU1903 left** | **2367 / 2367** |

**Things that would have gone wrong silently:**
1. **Finbuckle 10 drops its 64-character tenant id limit.** Without a fix, the EF model wants to `ALTER` `TenantId` on **72 tenant tables** to `nvarchar(450)`/`nvarchar(max)`. Every row-level-security predicate is bound to those columns. The in-memory tests can't see this. Only the SQL tests (`Migrate()` throws `PendingModelChangesWarning`) or the next `migrations add` would show it. **CI doesn't run the SQL tests**, so it would pass.
2. **Finbuckle 10 adds its tenant filter as a named EF 10 query filter.** Our soft-delete filter is anonymous, and EF 10 refuses to mix the two. This one is loud: 1104 tests fail. The fix is one line.

## 2. Inventory

No `global.json`, `Directory.Build.props/targets`, `Directory.Packages.props`, `nuget.config`, `.config/dotnet-tools.json` or Dockerfile exists in either repo. Package versions are pinned inline in each `.csproj`. The NuGet sources (nuget.org + GitHub Packages) come from the user-level NuGet.Config.

| Project | Repo | Type | Current TFM | Target TFM | Notes |
|---|---|---|---|---|---|
| `src/Elysian.csproj` | Elysian | Class library, packed as the `Elysian` NuGet package | net8.0 | **net10.0** | `Nullable`/`ImplicitUsings` on. No `LangVersion`, so it moves from C# 12 to C# 14. No trimming, AOT or `TreatWarningsAsErrors`. Embedded prompt resources. |
| `tests/Elysian.Tests/Elysian.Tests.csproj` | Elysian | xUnit v2 tests | net8.0 | **net10.0** | 40 SQL Server tests are no-ops unless `ELYSIAN_TEST_SQL` is set. |
| `functions/ElysianFunctions.csproj` | elysian-platform | Azure Functions v4, isolated worker (Exe) | net8.0 | **net10.0** | The only consumer of the `Elysian` package. None of the other repos (aspensmitha.com, robsmitha.com, thejourneyfi*, myjourneyatmpa.com) has a .NET project. |
| `tests/ElysianFunctions.Tests/ElysianFunctions.Tests.csproj` | elysian-platform | xUnit v2 tests | net8.0 | **net10.0** | |

Because there is a single consumer, I recommend **single-targeting net10.0** rather than multi-targeting net8.0;net10.0. EF Core 10 and Finbuckle 10 are net10-only, so multi-targeting would need two dependency graphs and two model behaviours (tenant id length, query filters) for no benefit.

## 3. Packages

`dotnet list package --outdated/--vulnerable --include-transitive/--deprecated` was run on a scratch copy. Latest versions and target frameworks were read from nuget.org on 6 Dec 2026.

### 3.1 Must change

| Package | Current | → Version | Why | Risk |
|---|---|---|---|---|
| Microsoft.EntityFrameworkCore, .SqlServer, .Design | 8.0.2 | **10.0.15** | Versioned with the framework. 8.0.2 is also very old within 8.0 (SqlClient 5.1.4). | Low. Trial A is green, and `has-pending-model-changes` reports no changes. |
| Microsoft.EntityFrameworkCore.InMemory (both test projects) | 8.0.2 | **10.0.15** | Must match EF Core. | Low |
| **Azure.Identity** | 1.13.1 | **≥ 1.17.1** (1.21.0 tested) | **Restore fails** with NU1605 (treated as an error): EF 10 → Microsoft.Data.SqlClient 6.1.7 needs Azure.Identity ≥ 1.17.1. 1.13.1 is also marked deprecated. | Low |
| **Finbuckle.MultiTenant**, .AspNetCore, .EntityFrameworkCore | 7.0.2 | **10.2.0** | 7.x is deprecated ("Legacy"). 10.x is the only line built for net10.0 / EF Core 10. 11.x needs net11.0 and, for revenue-generating use, the Open Source Maintenance Fee. 7.0.2 did run green on EF 10 in trial A, but nobody supports that combination. | **High.** This is the tenancy core. See §4.1. |
| Microsoft.NET.Test.Sdk (both test projects) | 17.11.1 | **18.12.0** | Current test platform for net10. | Low (tested) |
| MediatR | 12.3.0 | **15.0.0** (you hold a licence) | Not forced: 12.3.0 runs on net10. But 15.0.0 targets net10.0/net11.0 and is the supported line. It dropped net8/net9 targets, so it has to land with the net10 move, not before. | Low. Trial C is green (§4.5). |
| *Host:* Microsoft.Azure.Functions.Worker | 1.22.0 | **≥ 2.50.0** (2.52.0 tested) | Microsoft's isolated-worker guide gives 2.50.0 as the minimum for .NET 10. | Medium. Worker 2.x has breaking changes (§4.3). |
| *Host:* Microsoft.Azure.Functions.Worker.Sdk | 1.17.2 | **removed**, replaced by the `Azure.Functions.Sdk/1.1.0` project SDK | The guide's .NET 10 path is the new project SDK. | Medium (§4.3) |
| *Host:* Microsoft.Extensions.Configuration.UserSecrets | 6.0.1 | **10.0.15** | Align with the framework. | Low |

### 3.2 Should change (security or hygiene; not required to build)

| Package | Current | → Version | Why | Risk |
|---|---|---|---|---|
| Resend | 0.21.0 | **0.29.0** | Pulls in **Microsoft.AspNetCore.WebUtilities 8.0.20**, which has a High advisory ([GHSA-x33c-w48q-qrgc](https://github.com/advisories/GHSA-x33c-w48q-qrgc)). On net10 the SDK audits transitive packages by default, so every restore now warns NU1903. 0.29.0 has a net10.0 target and moves WebUtilities to 10.0.15. **Trial E:** compiles unchanged (`ResendEmailService.cs:63` `EmailSendAsync`), and all tests pass. The release notes for 0.22–0.29 list one notable change, in `Resend.Webhooks` signature verification (moved off Svix), which we don't use, plus the removal of the Resend CLI tool (0.24). | Low |
| Microsoft.Data.SqlClient | 5.1.4 (transitive) → 6.1.7 via EF 10 | **reference 7.1.2 directly** | Production signs in with a **SQL login** (confirmed), so Entra support isn't needed. 6.1.x brings in `Microsoft.Identity.Client.Broker`, whose native `runtimes/` grow the host publish from 82 MB to **148 MB**. 7.x moved the Entra dependencies out of the core package. **Trial D:** with a direct reference to 7.1.2, the Broker leaves the graph; all 2367 tests pass (including the 40 SQL tests over real connections on LocalDB), the host's 153 pass, and the publish is **85 MB**. | Low–Medium. Not yet exercised against Azure SQL itself (§8.4). |

The other High advisories reported today go away on net10 without any action (confirmed in the trial restore):
- Microsoft.Extensions.Caching.Memory 8.0.0 comes in through EF 8.
- System.Net.Http 4.3.0 and System.Text.RegularExpressions 4.3.0 come in through NJsonSchema.CodeGeneration → Fluid.Core → NETStandard.Library 1.6.1, and net10 package pruning removes them.

### 3.3 Compatible as-is (leave for now)

| Package | Current | Latest | Notes |
|---|---|---|---|
| Anthropic | 13.6.0 | 13.17.0 | Targets net8/net9/netstandard2.0, so it runs on net10 (tested). |
| AutoMapper | 16.3.0 | 17.0.0 | 16.x runs on net10. 17 adds net10/11 targets. The licence is a file, not an OSI licence, so check your AutoMapper licence key is in order (§8.6). |
| Azure.Security.KeyVault.Secrets / Storage.Blobs / Storage.Queues | 4.7.0 / 12.21.2 / 12.21.0 | 4.12.0 / 12.30.2 / 12.28.2 | Fine. Bump opportunistically. |
| CapitolSharp.Congress (GitHub Packages) | 0.0.8 | — | Your package. `lib/net8.0` runs on net10 (tested). |
| FluentValidation (+DI) | 11.9.2 | 12.2.0 | 12 is a major with removals. Not needed for this upgrade. |
| Google.Apis.Calendar.v3 | 1.75.0.4206 | 1.78.0.4320 | Fine. |
| Humanizer | 2.14.1 | 3.0.10 | 3.x is a major with breaking changes. 2.14.1 works. |
| Microsoft.IdentityModel.Protocols.OpenIdConnect | 8.23.0 | 8.25.0 | Versioned separately from the framework. Fine. |
| Newtonsoft.Json | 13.0.4 | — | Fine. |
| NJsonSchema (×4) | 11.0.0 | 11.6.2 | Fine. Its old transitive graph is pruned on net10. |
| SixLabors.ImageSharp | 3.2.1 | 4.1.4 | 4.x is a major. 3.2.1 works. CI still needs `SixLaborsLicenseKey` for Release builds. |
| Stripe.net | 53.2.0 | 53.2.0 | Already ships a net10.0 target. |
| Moq | 4.20.72 | 4.21.0 | Fine (tested). |
| xunit / xunit.runner.visualstudio | 2.9.2 / 2.8.2 | xunit.v3 / 4.0.2 | xunit v2 is marked Legacy (replaced by xunit.v3). It works with Test.Sdk 18 on net10 (tested). Moving to v3 is a separate piece of work. |
| *Host:* Worker.Extensions.Http 3.2.0, Storage.Blobs 6.8.2, Storage.Queues 5.5.5, Timer 4.3.1 | | Http 3.3.0, Blobs 6.8.3, Queues 5.5.6, Timer 4.3.1 | Built and published fine with Worker 2.52.0 at the current versions. Take the patch/minor bumps while you're in the file. Runtime behaviour is not yet exercised (§8.10). |

## 4. Breaking changes that affect us

### 4.1 Finbuckle.MultiTenant 7 → 10 (the risky part)

| # | Change | Where | Fix (verified in trial B) |
|---|---|---|---|
| F1 | **Query filters are now named, and EF 10 refuses to mix named and anonymous filters.** Finbuckle's tenant filter is named; our soft-delete filter is anonymous. Every context build throws `Both anonymous and named query filters cannot be applied simultaneously`, and **1104 tests fail**. | `src/Infrastructure/Context/AuditableEntityInterceptor.cs:76` (`ApplyGlobalIsDeletedFilter`, called from `ElysianContext.cs:122`) | `entityTypeBuilder.HasQueryFilter("SoftDelete", lambda);`. The `PlatformContext` filters (`PlatformContext.cs:45–76`) aren't multi-tenant and don't change. |
| F2 | **The 64-character tenant id limit is removed.** Finbuckle no longer sets `HasMaxLength(64)`, so the model wants **72 `AlterColumn`s**: `TenantId nvarchar(64)` → `nvarchar(450)` (25 indexed) or `nvarchar(max)` (47). Row-level-security predicates are schema-bound to those columns. The in-memory tests pass anyway; the SQL tests fail on `Migrate()` with `PendingModelChangesWarning`. | `src/Infrastructure/Context/ElysianContext.cs:120–126` | After `base.OnModelCreating(modelBuilder)`, set length 64 on `TenantId` for every `e.IsMultiTenant()` entity. With that, `dotnet ef migrations has-pending-model-changes` reports **no changes**, so **no migration and no production SQL script are needed**. |
| F3 | Extension namespaces moved to `{Package}.Extensions` (`IsMultiTenant()`, `AddMultiTenant()`, …). About 80 errors, all mechanical. | `src/Domain/Data/*.cs` (entity configs), `src/Infrastructure/DependencyInjection.cs`, `ElysianContext.cs:133`, tests | Add `<Using Include="Finbuckle.MultiTenant.Extensions" />`, `…EntityFrameworkCore.Extensions`, `…AspNetCore.Extensions` and `…Abstractions.Extensions` to the csproj, or add usings per file. |
| F4 | `EFCoreStoreDbContext` moved namespace. | `src/Infrastructure/Context/TenantContext.cs:2` | `using Finbuckle.MultiTenant.EntityFrameworkCore.Stores;` |
| F5 | `IMultiTenantStore.TryGetAsync` / `TryGetByIdentifierAsync` became `GetAsync` / `GetByIdentifierAsync`. | `src/Application/Features/Members/Commands/InviteCommands.cs:115`, `src/Infrastructure/Services/EdgeClientValidator.cs:43`; *host:* `functions/Middleware/EdgeTenantMiddleware.cs:55`, `functions/PlaidFunctions.cs:30`, `functions/Services/StartupWarmup.cs:80` | Rename. **Confirm with a test that an unknown identifier still returns null rather than throwing**, because the edge gate depends on it. |
| F6 | `MultiTenantContext<T>` is immutable, so there is no parameterless constructor or initializer. | `ElysianContext.cs:137`; *host:* `EdgeTenantMiddleware.cs:57`, `PlaidFunctions.cs:40`; **24 test sites** (incl. `TestHost.cs`, `Billing/*Tests.cs`, `*SqlTests.cs`); *host test:* `EdgeGateTests.cs:32` (namespace only) | `new MultiTenantContext<ElysianTenantInfo>(tenant)` |
| — | `TenantInfo` became a record, and `ITenantInfo` was re-added in 10.0.2. | `src/Domain/Data/ElysianTenantInfo.cs`, already `record ElysianTenantInfo : ITenantInfo` | No change; it compiled as is. |

Recommended follow-up, separate from the upgrade: with named filters, the `IgnoreQueryFilters()` calls on the **tenant** context could become `IgnoreQueryFilters(["SoftDelete"])`. They would then stop dropping the tenant filter along with the soft-delete one; today only row-level security backs them up. Sites: `ClientGalleryJobs.cs:128,131,301`, `ClientGalleryProofing.cs:191`, `ProcessClientGalleryMediaCommand.cs:368,381,384,387,438,443,448`, and the comment at `UntrackBillCommand.cs:14`.

### 4.2 EF Core 9 and 10

| Change (official list) | Affects us? | Evidence |
|---|---|---|
| EF 9: `Migrate()` throws on pending model changes (High) | **Yes, as a guard.** No pending changes on EF 10 alone. With Finbuckle 10 there are pending changes until F2 is fixed. | `Migrate()` runs in 7 SQL test classes (`RowLevelSecurityTests.cs:78`, `ClientGallery*SqlTests.cs`, `HomeSummarySqlTests.cs:53`) and in hosts in Development. |
| EF 9: migrations inside a user transaction throw (High) | No. `Migrate()` is never called inside a transaction. | The `BeginTransactionAsync` sites (`ClientGalleryLookups.cs:139`, `ClientGalleryMarks.cs:294,782`, `AssistantActions*.cs`, `AssistantLimiter.cs:26`, …) wrap application writes only. |
| EF 9/10: migration locking; EF 10 gives each migration its own transaction again | Behavioural only. The RLS migrations (`migrationBuilder.Sql`) apply fine on LocalDB. | 40/40 SQL tests pass |
| EF 10: `ExecuteUpdate` takes a non-expression lambda | No. Only code that builds the setter expression by hand breaks. | About 20 `SetProperty` lambda sites, e.g. `ClientGalleryArchives.cs:168`, `ClientGalleryMarks.cs:303`, all compile unchanged. |
| EF 10: parameterised collections → `IN (@p1, @p2, …)` instead of `OPENJSON` | Low. Query plans may change for `Contains` over lists. | Watch Query Store after deploy. To revert globally: `UseParameterizedCollectionMode(ParameterTranslationMode.Parameter)`. |
| EF 10: `Application Name` injected into connection strings | Low. Changes connection-pool identity; no effect on `SESSION_CONTEXT`. | `TenantSessionContextInterceptor` sets the tenant on each open, and the pooled-connection RLS test passes. Optionally set `Application Name` yourself. |
| EF 10: SqlClient 6.1 brings `Microsoft.Identity.Client.Broker` | **Yes, size.** Host publish grows 82 MB → 148 MB (`runtimes/` is 67 MB). | Fixed by referencing SqlClient 7.1.2 directly: publish is 85 MB (§3.2). |
| EF 10: `json` column type under `UseAzureSql`/compat ≥ 170 | No. We use `UseSqlServer` and store JSON as strings through value converters. | `DependencyInjection.cs:66,74,84`; `ClientGallery.cs:193–225` |
| EF 10: new EF1003 analyzer (raw SQL built by concatenation) | Warnings only, in tests. | `ClientGalleryDeliverySqlTests.cs:175`, `ClientGalleryOperationsSqlTests.cs:145`, `ClientGalleryProofingSqlTests.cs:304` |
| Model snapshot `ProductVersion` 8.0.2 | Cosmetic. It becomes 10.0.x on the next migration. | `src/Migrations/ElysianContextModelSnapshot.cs:20` |

### 4.3 Azure Functions worker 1.x → 2.x and the new project SDK (host)

| Change | Where | Fix (verified) |
|---|---|---|
| The `WriteAsJsonAsync(value, HttpStatusCode)` overload is gone. 2.x no longer forces 200, so the old workaround for issue #776 isn't needed. | `functions/Middleware/ExceptionHandlingMiddleware.cs:127–129` | `await newHttpResponse.WriteAsJsonAsync(result);` (the code is already set by `CreateResponse(code)`). **Check locally that error responses keep their 4xx codes.** |
| `Azure.Functions.Sdk` adds `host.json`/`local.settings.json` as Content by default, so the explicit items now fail with NETSDK1022. | `functions/ElysianFunctions.csproj` (`<Content Include="host.json" />`, `<Content Include="local.settings.json" …/>`) | Remove them, plus `OutputType`, `AzureFunctionsVersion` and the `Worker.Sdk` reference. Verified: `local.settings.json` is **still not published**, but `local.settings.example.json` now is. `functions.metadata` is no longer produced (`worker.config.json` has `workerIndexing: true`). |
| Service-provider scope validation is on by default in Development. | DI registrations in `Elysian/src/Infrastructure/DependencyInjection.cs` + `functions/Program.cs` | Unit tests won't catch this. Run the host locally (`docs/local-dev.md`). |
| `EnableUserCodeException` on by default; empty entries included in trigger payloads | `ExceptionHandlingMiddleware.cs:30–104` switches on the exception it catches directly, with no unwrapping | No change expected. Covered by the local run. |
| `IHostBuilder` + `ConfigureFunctionsWorkerDefaults` | `functions/Program.cs:16,58` | Still supported. No change. |

### 4.4 .NET 9 and .NET 10 runtime, SDK and C#

| Change | Affects us? | Where / evidence |
|---|---|---|
| .NET 9: ZIP `CompressionLevel.NoCompression` writes *Stored* entries | **No change for us (tested).** A scratch program called the real `ClientGalleryZip.WritePartAsync` on a stream that can't seek, once on net8.0 (8.0.32) and once on net10.0 (10.0.13). Both write Stored entries with the data-descriptor flag, and the files are **byte-identical apart from the 8 timestamp bytes**. The net10 file opens correctly (all 4 files, right sizes, accented name intact) in Info-ZIP `unzip -t`, PowerShell `Expand-Archive`, **Windows Explorer's ZIP folder** (via Shell COM) and Windows `tar.exe` (libarchive 3.8.9). | `src/Application/Features/ClientGalleries/ClientGalleryZip.cs:244–254`. Not testable here: macOS Archive Utility and iOS/Android Files. Since the bytes are unchanged, they behave as today. |
| .NET 10 SDK: `dotnet restore` audits transitive packages by default | Yes. One NU1903 warning remains (WebUtilities via Resend). Not an error, since nothing sets `TreatWarningsAsErrors`. | §3.2 |
| C# 14 first-class spans: `array.Contains(x)` in expression trees binds to `MemoryExtensions` | No failures. EF 10 translates it, and Moq setups pass. | All tests green on net10 |
| C# 14 `field` keyword | No. `field` only appears as a method parameter or local, never inside a property accessor. | e.g. `SiteOrders.cs:811`, `BookingAvailabilitySettings.cs:173` |
| .NET 9: HttpClientFactory uses `SocketsHttpHandler` as the primary handler; URI queries redacted in logs | No casts or `ConfigurePrimaryHttpMessageHandler`. The redaction actually helps: it hides tokens passed in query strings (Instagram/Graph). | `DependencyInjection.cs:112–512` (`AddHttpClient`) |
| .NET 10: configuration binding preserves JSON `null` | Negligible. Tenant settings are overlaid with Newtonsoft, not the binder. | `TenantSettingsReader.cs:103–108`; binder only at `DependencyInjection.cs:425,473` |
| .NET 10: `System.Linq.AsyncEnumerable` in-box | No. `System.Linq.Async` isn't referenced. | |
| .NET 9: BinaryFormatter always throws | No usage. | |
| Nullable warnings | Unchanged: 529 before and after (908 CS8618 lines, etc.), plus the new EF1003 and NU1903. None become errors. | |

### 4.5 MediatR 12.3.0 → 15.0.0

| Change (release notes) | Affects us? | Where / fix (verified in trial C) |
|---|---|---|
| 12.5.0: `RequestHandlerDelegate<T>` now takes a `CancellationToken` (with a default), "passing CancellationToken to the call chain" | **Tests only.** The six behaviours call `next()`, which still compiles. Test fakes written as `() => …` lambdas or parameterless local functions don't. | Fix the 9 sites: `tests/Elysian.Tests/Platforms/ModuleTests.cs:82,93,120` and `UserManagement/UserManagementAuthorizationTests.cs:116` (`() =>` → `_ =>`); local `Next()` functions in `Platforms/MembershipTests.cs:375` and `Platforms/TenantProvisioningTests.cs:181` → `Next(CancellationToken _ = default)`. **Recommended:** have the behaviours pass the token on, `next(cancellationToken)`, in `src/Application/Behaviors/{ApiException,Authorization,Logging,Module,Performance,Validation}Behavior.cs`. |
| 13.0: licence key required; dual commercial/OSS licence | Already handled. With no key set in code, MediatR 14.2+ falls back to `MEDIATR_LICENSE_KEY`, then `LUCKYPENNY_LICENSE_KEY`. **The Function App already gets `LUCKYPENNY_LICENSE_KEY` from Key Vault** (`elysian-platform/infra/main.bicep:177`), which AutoMapper uses today. A missing or invalid key only logs; it never throws. Validation is offline. | No code change, provided the key is a **Bundle** edition (AutoMapper + MediatR), §8.6. Add the key to `local.settings.json` too, or local runs will log licence warnings. |
| 12.4.1: auto-registration of generic handlers is opt-in | No generic handlers. All tests pass. | — |
| 14.1: notification handlers de-duplicated; 14.3: open-behaviour type parameters inferred from generic constraints | No notifications or `Publish`. The behaviours have only `where TRequest : notnull`. | — |
| 14.0/15.0: targets net10.0/net11.0; net8/net9 dropped in 15.0 | Must move together with net10. | — |
| Two-argument `cfg.AddBehavior(typeof(IPipelineBehavior<,>), typeof(X<,>))` | Still compiles and runs in the same order, per the pipeline tests. | `src/Application/DependencyInjection.cs:25–34` |

## 5. Build, tooling and infrastructure

### 5.1 SDK and tooling
- **This machine already builds with SDK 10.0.402**: there's no `global.json`, so the newest installed SDK wins. 8.0.426 is also installed. Add a `global.json` (`"version": "10.0.100", "rollForward": "latestFeature"`) so CI and local builds agree.
- `dotnet-ef` global tool 10.0.14 works, but warns that it's older than the 10.0.15 runtime. Update it.
- No trimming, AOT, single-file or source generators of our own. The Functions SDK brings its own generators.
- `Microsoft.EntityFrameworkCore.Design` flows to consumers because `PrivateAssets` is commented out (`src/Elysian.csproj:32–35`). Roslyn assemblies already ship in the Function App today (`Microsoft.CodeAnalysis.*`), and on EF 10 `Microsoft.Build.Framework` and `Workspaces.MSBuild` join them. See §8.7.

### 5.2 CI/CD

| File | Today | Change |
|---|---|---|
| `Elysian/.github/workflows/ci.yml` (windows-latest), `release.yml` (ubuntu-latest); also `elysian-platform/.github/workflows/deploy-functions.yml` (`setup-dotnet@v4`, `checkout@v4`) | Change: **`actions/setup-dotnet@v6`** (latest v6.1.0) with `dotnet-version: '10.0.x'`, and **`actions/checkout@v7`** (latest v7.0.1), which clears the Node.js 20 deprecation warnings. Read each action's release notes for its `with:` inputs before bumping two majors. Today: `actions/setup-dotnet@v1` with `dotnet-version: ${{ env.DOTNET_VERSION }}`. **Confirmed from the run logs: the step receives only `source-url`.** `DOTNET_VERSION` is undefined, and there are no repository or `Production` environment variables, so setup-dotnet just writes NuGet credentials and the build uses the runner's preinstalled SDK. The runs are healthy: the last 11 runs (CI and Release, v0.0.115–v0.0.120) succeeded, with 2367/2367 tests. The one failure (CI `47595719274`, 6 Dec) was the Six Labors licence key ("The given key 'Kind' was not present"), not code. Both workflows also warn that `checkout@v4`/`setup-dotnet@v1` target the deprecated Node.js 20. | Pin `global.json` too. Keep `SixLaborsLicenseKey`. Consider a job step that runs the SQL tests (`ELYSIAN_TEST_SQL`) against a SQL Server service container. That is what would have caught F2. |
| `elysian-platform/.github/workflows/deploy-functions.yml:18` | `DOTNET_VERSION: '8.0.x'` | `'10.0.x'` |
| `elysian-platform/infra/main.bicep:368` | `runtime: { name: 'dotnet-isolated', version: '8.0' }` on Flex Consumption (FC1, Linux). The live app `elysian-sites` (resource group `SmithaConsulting`, East US 2) reports runtime `dotnet-isolated 8.0`. | `version: '10.0'`. **Confirmed:** `az functionapp list-flexconsumption-runtimes --location eastus2 --runtime dotnet-isolated` gives `functionAppConfigProperties.runtime = { name: 'dotnet-isolated', version: '10.0' }`. It is the region's **default**, with end of life 10 Nov 2028; 8.0 and 9.0 are listed with end of life 10 Nov 2026. The owner applies Bicep. |
| Dockerfiles / container images | none in any repo | n/a |
| Docs | `elysian-platform/infra/README.md:10` (".NET 8 isolated"), `docs/gallery-delivery/PLAN.md:96,1369`, and `Elysian/CLAUDE.md` ("`src/Elysian.csproj` (net8.0)") | Update the wording. |

## 6. Test baseline (.NET 8)

- **Elysian.Tests**: xUnit 2.9.2, runner 2.8.2, Test.Sdk 17.11.1, Moq 4.20.72, EF InMemory 8.0.2.
  - Clean Debug build: **0 errors, 529 warnings** (CS86xx nullable, xUnit1031/2029, EF1002).
  - Tests: **2367 passed, 0 failed, 0 skipped**.
  - The 40 SQL Server tests silently pass as no-ops unless `ELYSIAN_TEST_SQL` is set. With `ELYSIAN_TEST_SQL=Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True;Encrypt=False`: **40 / 40 passed**.
- **In-repo build note:** the first in-repo build failed with MSB3021, because `tests/Elysian.Tests/bin/Debug/net8.0/Elysian.dll` was locked by another process (probably Visual Studio or a test host). That run's 2367 passes may have used an older test build. The numbers above come from a clean rebuild into a scratch artifacts folder. Run from there, one test (`No_file_that_serves_a_visitor_writes_its_own_filter`) fails only because it walks up from `bin` looking for `src/`. That's an artifact of the scratch path, not a defect.
- **Flaky test:** `ClientGalleryOperationsSqlTests.A_move_delivered_several_times_at_once_is_made_once` failed once in a full net10 run (trial B). It passed 4/4 alone on each net10 build and 3/3 on net8. It's timing-sensitive under load, and I don't attribute it to the upgrade.
- **Host tests** (elysian-platform, built from a scratch export against the released Elysian 0.0.120): **153 / 153 on net8.0**, 0 errors, 47 warnings. On the net10 trials: 153 / 153.
- **Runners:** no change needed for this upgrade. Test.Sdk → 18.12.0. Moving xunit v2 → v3 is optional and separate.

## 7. Recommended order and plan

Library first, then the host, then infrastructure; that's the order the package dependency forces. Do it as one library release with one commit per step, so a problem can be bisected.

**Elysian (branch `feature/net10` off `master`)**
1. **Tooling:** add `global.json` (SDK 10.0.1xx, `latestFeature`). Fix both workflows: `setup-dotnet@v6` with `dotnet-version: '10.0.x'`, and `checkout@v7`. Update `dotnet-ef` to 10.0.15.
2. **Framework + EF:** both projects → `net10.0`; EF Core (+InMemory) → 10.0.15; Azure.Identity → 1.21.0; Test.Sdk → 18.12.0. Build and test with `ELYSIAN_TEST_SQL` set. Expect all green (trial A).
3. **Finbuckle 10.2.0:** F1–F6 from §4.1. Add these tests:
   - *Every tenant table's `TenantId` stays at 64 characters* (catalogue test, next to `RowLevelSecurityCatalogTests`).
   - *The model has no changes without a migration*: `context.Database.HasPendingModelChanges()` on a SQL Server-configured context. It needs no connection, so it runs in CI without SQL Server.
   - *An edge client naming an unknown tenant is still refused* (F5 semantics).
   - Re-run the whole suite **with** `ELYSIAN_TEST_SQL`.
4. **Resend → 0.29.0**, after checking `ResendEmailService.cs` against its changes. This clears NU1903. **MediatR → 15.0.0**: fix the 9 test fakes and pass `cancellationToken` to `next(...)` in the six behaviours (§4.5).
5. **Add `<PackageReference Include="Microsoft.Data.SqlClient" Version="7.1.2" />`** to `src/Elysian.csproj` (§3.2), with a comment saying why: production uses SQL logins, and this keeps the Entra Broker out of the Function App. Re-run the SQL tests.
6. ~~Manual ZIP check~~: done, and the output is unchanged (§4.4). Optional: open one real download on a Mac or phone after release.
7. Update `CLAUDE.md` and the docs.
8. Per CLAUDE.md, `dotnet pack … -p:Version=<next>-local.1` and build the host against it. Delete that version from `~/.nuget/packages/elysian` afterwards.
9. Merge `--no-ff`, tag `v0.0.<next>` on the merge commit, and wait for the Release run in Actions. **No migration means no production SQL script for this release.**

**elysian-platform**

10. `functions/ElysianFunctions.csproj` → `<Project Sdk="Azure.Functions.Sdk/1.1.0">`, `net10.0`. Remove `OutputType`, `AzureFunctionsVersion`, the `Worker.Sdk` reference and the two `<Content>` items. Worker → 2.52.0; UserSecrets → 10.0.15; Elysian → the new version. Tests project → net10.0, EF InMemory 10.0.15, Test.Sdk 18.12.0.
11. Code fixes: `ExceptionHandlingMiddleware.cs:129`, `EdgeTenantMiddleware.cs:55,57`, `PlaidFunctions.cs:30,40`, `StartupWarmup.cs:80`, `EdgeGateTests.cs` (using).
12. `deploy-functions.yml` → `10.0.x`, with `setup-dotnet@v6` and `checkout@v7`.
13. **Run the whole platform locally** (`docs/local-dev.md`). Exercise HTTP through the edge, a queue trigger, a blob trigger, a timer, and the error paths (400/403/404/409/429 status codes). Watch for DI scope-validation errors.
14. **Coordinated cut-over**, done by the owner in one window. Microsoft's guidance ("Update language stack versions"):
    - Changing the stack version **restarts the app**: typically 30–60 s unavailable, and in-flight executions are terminated.
    - Publish the updated code *before* changing the stack.
    - Flex has **no deployment slots**, so verify on a non-production Function App first.
    
    A net10 build won't start on the 8.0 stack, and a net8 build won't start on 10.0 (no major roll-forward), so run the deploy workflow and then apply the Bicep `'10.0'` change immediately. Expect a few minutes of errors at a quiet hour. Queue messages that fail in that gap are retried (`maxDequeueCount: 5`). Optionally, enable the `RollingUpdate` site-update strategy (public preview on Flex) beforehand, so later deploys drain instead of killing executions. Afterwards, check that requests go to the right tenant, then check row-level security and Application Insights failures.

**Rollback:** revert the host commit and set the Bicep runtime back to `'8.0'`, which is unsupported but still runs. The previous Elysian package version is still in GitHub Packages. There is no schema change to undo.

## 8. Open questions and what I couldn't verify

1. ~~CI history and `DOTNET_VERSION`.~~ **Resolved with `gh`:** runs are green, and `DOTNET_VERSION` is empty (§5.2). The runner's SDK version isn't printed in the logs. Pinning it with `global.json` plus `dotnet-version: '10.0.x'` makes that moot.
2. ~~Flex Bicep runtime string.~~ **Resolved with `az`:** `'10.0'` (§5.2).
3. **Cut-over gap on Flex.** *Mostly resolved:* a stack change restarts the app straight away (30–60 s), and there are no slots (§7 step 14). Not tested: exactly how long the app errors between deploy and stack change. A one-off trial on a throwaway Flex app would answer it.
4. ~~SQL authentication mode.~~ **Resolved:** the production connection string uses a **SQL login**, checked by the owner against the connection-string secret in the platform's Key Vault without displaying it. So reference SqlClient 7.1.2 (§3.2). *Still to do:* nothing here has connected to **Azure SQL** with SqlClient 7.1. Only LocalDB was tested. Before cut-over, run the host locally (or a non-production Function App) against the production database and check sign-in and TLS. SqlClient's major-version release notes (7.0) weren't reviewed line by line. **If Entra-only sign-in is ever turned on for the servers, SqlClient 7 will need its separate Entra package.**
5. ~~Finbuckle 10.x support horizon.~~ **Resolved with `gh`.** The README says: "Beginning with MultiTenant v10, major version releases align with .NET major version releases… critical security and severe bug fixes will be released for prior versions which target .NET versions supported by Microsoft." The 8.x and 9.x lines got their last releases (8.1.21, 9.4.16) on 10 Nov 2026, the day .NET 8/9 support ended, so the pattern holds. **10.x should get critical fixes until .NET 10's end of support (Nov 2028)**, under Apache-2.0 with no maintenance fee. The `10.x` branch is active: commits on 3 Dec, and a dependency PR (#1252) open on 5 Dec.
6. ~~Licence key edition.~~ **Resolved:** the Lucky Penny key is a **Bundle** key, so MediatR 15 picks up the existing `LUCKYPENNY_LICENSE_KEY` (`main.bicep:177`) with no changes.
7. **Is `Microsoft.EntityFrameworkCore.Design` meant to flow to the host?** (`PrivateAssets` is commented out.) If not, `PrivateAssets=all` drops Roslyn/MSBuild from the Function App. Check that `dotnet ef` from elysian-platform, if anyone runs it there, still works.
8. ~~ZIP compatibility.~~ **Resolved:** the bytes are unchanged by the upgrade (§4.4). **A separate, pre-existing finding, not caused by the upgrade:** read as a *stream* rather than as a file, our ZIPs lose their first file. `cat part.zip | tar.exe -xf -` (libarchive's streaming mode) silently extracts 3 of 4 files, and `DSC_0001.jpg` is missing. The net8 file behaves the same. The cause is that entries written to a stream that can't seek carry no sizes or CRC in their local headers; they come in a data descriptor after the data, so a streaming reader has to guess where each Stored entry ends. Every tool that reads the ZIP's directory at the end (Explorer, Expand-Archive, Info-ZIP, `tar` on a file, and presumably macOS and phones, which save the download first) is unaffected. It's worth a ticket only if clients ever report a photo missing from a download.
9. **Flaky concurrency test** (§6). Consider giving it more slack.
10. **Host runtime behaviour on Worker 2.x:** *Partly resolved (§0):* the host starts under `func start` with Core Tools 4.139.0 and serves HTTP with correct status codes. Still unchecked: queue, blob and timer triggers, the full platform through the Workers and admin app, cold start and publish size on Flex. Originally only compilation, unit tests and `publish` were verified; nothing was run under `func start` or in Azure. `func` isn't on PATH. Visual Studio's bundled Core Tools are in `%LOCALAPPDATA%\AzureFunctionsTools\Releases` (latest 4.139.0), recent enough that they should run a .NET 10 worker, but I haven't confirmed that by running them. This is the main check left before cut-over (§7 step 13), together with a first connection to Azure SQL over SqlClient 7.1 (§8.4).
11. **`local.settings.example.json` is now published** with the new SDK. It's harmless if it holds no real values; exclude it if you prefer.
12. ~~.NET 10 or .NET 11?~~ **Decision: .NET 10.** .NET 11 (STS, released 10 Nov 2026) is supported only until Nov 2028, about the same as .NET 10 LTS (Microsoft's support page gives 14 Nov 2028 for both; the Flex runtime list gives 10 Nov 2028 for 10), so 11 buys no extra support time. It costs:
    - **Finbuckle 11:** the Open Source Maintenance Fee for revenue-generating use, plus a far larger rewrite. The context accessor and setter are removed in favour of ambient tenant scopes. And a query with no tenant set **silently returns no rows instead of throwing**, which turns today's loud failures in tenant jobs into quiet ones.
    - **EF Core 11 and SqlClient 7 as defaults:** both a month old, against a year of patches on 10.
    - **No trial evidence:** everything here was proven on 10.
    
    The next LTS, .NET 12 (Nov 2027), can be reached straight from 10, the same LTS-to-LTS jump this upgrade makes from 8.
