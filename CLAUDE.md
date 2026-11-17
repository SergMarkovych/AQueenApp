# AQueenApp

Project-specific instructions live next to this file. Add your conventions, architecture notes, and feature documentation as needed.

## Architecture (scaffolded baseline)

- **AQueenApp** — Web API: controllers, facades (business logic), repositories (data access), DbContext.
- **AQueenAppTest** — MSTest tests using real DI (no mocks). See `AQueenAppTest/TestBase/`.
- **AQueenTypes** (assembly `AQueenMessages`) — DTOs, Messages, Enums, Configurations shared across projects.
- **AQueenHelper** — typed HTTP client for other apps to consume this API.
- **AQueenNuGet** — packages Helper + Types as a NuGet for downstream consumers.
- **AQueenTester** — console app for manual smoke tests against the Helper.

## House conventions baked into this scaffold

- **C# 12 primary constructors** for DI: `public class FooFacade(IBarRepository repo, ILogger<FooFacade> logger) : IFooFacade { ... }`
- **`async Task<T>` for I/O**, `.ConfigureAwait(false)` in library code, no `async void` except event handlers.
- **DI registration** via partial-class extensions in `AQueenApp/DependencyInjection/` — one file per concern (Facade, Repository, Caching, etc.).
- **Tests use real services** via `ServiceHelper.GetRequiredService<T>()` — no mocks. EF Core InMemory provider for fast iteration.
- **Result returned from facades** uses a simple `Result<T>` pattern. Adjust to your project's preferred result/error model.
- **Auth placeholder:** `[Authorize]` on controllers. Wire your real auth (Entra ID, JWT, custom attribute) in `ServiceExtensions.AddAuthentication`.

## Working in a git worktree

`Comms` is consumed as a **NuGet `PackageReference`** (`AQueenApp/AQueenApp.csproj:40`), restored from the `myaitesting2026` Azure Artifacts feed (or the global NuGet cache) — **not** a layout-relative project reference. So building or testing from a worktree needs **no sibling Comms worktree**. If the feed is unreachable but the package is already cached, restore/build with `-p:NuGetAudit=false`.

## Getting started

See `README.md` in this folder. New or wiped machine (tools, Norton TLS for `az`, `az login`, secrets): `.claude/runbooks/machine-setup.md`. **No CI agent, service or scheduled job runs on the owner's PC, by the owner's choice:** never install, register or start one. Pipeline runs queue forever; merge a PR only after a local full-suite run (`dotnet test AQueenApp.slnx -p:NuGetAudit=false`, `Failed: 0`) on its head commit.
