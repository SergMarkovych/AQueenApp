# AQueenApp

ASP.NET Core (net10.0) Web API scaffolded from `.claude/templates/dotnet-backend-app/`.

## Projects

- **AQueenApp** — Web API (controllers, facades, repositories, DbContext)
- **AQueenAppTest** — MSTest tests (no mocking; real DI)
- **AQueenTypes** (assembly `AQueenMessages`) — shared DTOs / Messages / Enums / Configurations
- **AQueenHelper** — typed HTTP client consumed by other apps
- **AQueenNuGet** — packages Helper + Types as a NuGet (`AQueen`)
- **AQueenTester** — console app for manual smoke tests of the Helper

## Getting started

1. Fill in `AQueenApp/appsettings.Development.json` (connection strings, secrets).
2. Add your first migration: `dotnet ef migrations add Initial --project AQueenApp`.
3. Uncomment the `context.Database.Migrate();` block in `AQueenApp/Program.cs` so the app auto-migrates on startup. (It ships commented out so the freshly scaffolded app boots without a real connection string.)
4. Apply: `dotnet ef database update --project AQueenApp` (or just run the app once the migrate block is uncommented).
5. Run: `dotnet run --project AQueenApp`.

The seeded **Sample** entity + facade + repository + controller exists as a working example. Rename or delete once you add your real entities.

## Auth

The scaffold ships with `[Authorize]` on controllers and a placeholder `AddAuthentication` block in `ServiceExtensions`. Wire your real provider (Entra ID, OIDC, JWT, etc.) there.

## Tests

`AQueenAppTest` boots a real `WebApplicationFactory<Program>` with the InMemory EF provider. Inherit from `TestServiceBase` for service-only tests, or `TestAuthenticationBase` for tests that need an authenticated principal. No mocks.
