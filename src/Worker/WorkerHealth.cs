using System.Globalization;

namespace InvoiceOS.Worker;

/// <summary>Liveness for a process without an HTTP listener: the loop touches a heartbeat file after every completed round and the
/// container health check (<c>dotnet InvoiceOS.Worker.dll --healthcheck</c>) fails when it is missing or older than the limit.
/// The limit must exceed the longest single job round (database command timeout is 330 s), so a stuck loop is detected, a long job is not.</summary>
public static class WorkerHealth
{
    public const string DefaultFile = "/tmp/invoiceos-worker.heartbeat";
    public const int DefaultMaxAgeSeconds = 900;

    public static void Beat(string path, DateTimeOffset now)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        File.Move(tmp, path, overwrite: true);
    }

    public static bool IsHealthy(string path, TimeSpan maxAge, DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (!long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var secs)) return false;
            var age = now - DateTimeOffset.FromUnixTimeSeconds(secs);
            return age >= TimeSpan.FromSeconds(-60) && age <= maxAge;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Exit code for <c>--healthcheck</c>: 0 healthy, 1 not. Reads Worker__HeartbeatFile / Worker__HeartbeatMaxAgeSeconds.</summary>
    public static int Check(Func<string, string?> env, DateTimeOffset now)
    {
        var file = env("Worker__HeartbeatFile") is { Length: > 0 } f ? f : DefaultFile;
        var max = int.TryParse(env("Worker__HeartbeatMaxAgeSeconds"), NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : DefaultMaxAgeSeconds;
        return IsHealthy(file, TimeSpan.FromSeconds(max), now) ? 0 : 1;
    }
}
