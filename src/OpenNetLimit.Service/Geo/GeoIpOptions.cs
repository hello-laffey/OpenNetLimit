namespace OpenNetLimit.Service.Geo;

public static class GeoIpOptions
{
    public const string DefaultDatabaseFileName = "dbip-country-lite.mmdb";

    public static string? ResolveDatabasePath(string? envPath, string dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath.Trim();

        var defaultFile = Path.Combine(dataDirectory, DefaultDatabaseFileName);
        return File.Exists(defaultFile) ? defaultFile : null;
    }
}
