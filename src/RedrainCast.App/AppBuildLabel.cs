using System.Globalization;

namespace RedrainCast.App;

internal static class AppBuildLabel
{
    internal static string Debug(string releaseLabel, string timestamp)
    {
        var buildTime = DateTime.ParseExact(timestamp, "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None);
        return $"{releaseLabel}-Debug-{buildTime.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}";
    }
}
