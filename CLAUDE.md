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

The engine references `CommsHelper` via a layout-relative path (`AQueenApp/AQueenApp.csproj`: `..\..\Comms\CommsHelper\CommsHelper.csproj`), which assumes the non-worktree checkout `D:\Git\AQueenApp` → `D:\Git\Comms`. Building or testing from a worktree (e.g. `D:\Git\_wt\AQueenApp-*`) resolves that to `D:\Git\_wt\Comms`, which won't exist. Before running tests from a worktree, add a sibling Comms worktree:

```
git -C D:/Git/Comms worktree add --detach D:/Git/_wt/Comms master
```

## Getting started

See `README.md` in this folder.
