namespace AQueen.Types;

// AB#862: the run API's bearer token. The host creates it on first start and keeps it in the
// host-only secret store (%LOCALAPPDATA%\AQueen\secrets) under SecretName; the dashboard and
// AQueenHelper send it as "Authorization: Bearer <token>". It is never a configuration value,
// an environment variable or a query parameter. Rotate it by deleting the secret and
// restarting the host.
public static class ApiTokenContract
{
    public const string SecretName = "AQUEEN_API_TOKEN";

    public const string Scheme = "Bearer";
}
