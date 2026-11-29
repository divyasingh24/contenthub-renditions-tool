using System.Net;

namespace ContentHub.RenditionsTool;

/// <summary>Retries calls that failed for a temporary reason (timeouts, 429, 5xx), with a growing delay.</summary>
public static class Retry
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> action, string what, int maxAttempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex))
            {
                var delay = TimeSpan.FromSeconds(10 * Math.Pow(2, attempt - 1)); // 10, 20, 40, 80 s
                Log.Warn($"{what} failed ({ex.GetBaseException().Message}). Retry {attempt}/{maxAttempts - 1} in {delay.TotalSeconds:0}s.");
                await Task.Delay(delay);
            }
        }
    }

    public static Task RunAsync(Func<Task> action, string what, int maxAttempts = 5)
        => RunAsync(async () => { await action(); return true; }, what, maxAttempts);

    private static bool IsTransient(Exception ex)
    {
        var inner = ex.GetBaseException();
        if (inner is TimeoutException or TaskCanceledException) return true;
        if (inner is HttpRequestException http && http.StatusCode is { } code)
            return code == HttpStatusCode.TooManyRequests || (int)code >= 500;

        // The SDK wraps HTTP errors in its own exception types; fall back to the message.
        var msg = inner.Message;
        return msg.Contains("429") || msg.Contains("500") || msg.Contains("502") || msg.Contains("503")
            || msg.Contains("504") || msg.Contains("timed out", StringComparison.OrdinalIgnoreCase);
    }
}

public static class Log
{
    public static void Info(string message) => Write(message, ConsoleColor.Gray);
    public static void Ok(string message) => Write(message, ConsoleColor.Green);
    public static void Warn(string message) => Write(message, ConsoleColor.Yellow);
    public static void Error(string message) => Write(message, ConsoleColor.Red);

    private static void Write(string message, ConsoleColor color)
    {
        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
        Console.ForegroundColor = previous;
    }
}
