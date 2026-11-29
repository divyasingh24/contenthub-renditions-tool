using Newtonsoft.Json.Linq;
using Stylelabs.M.Sdk.WebClient;
using Stylelabs.M.Sdk.WebClient.Authentication;

namespace ContentHub.RenditionsTool;

/// <summary>Connection details for one Content Hub instance.</summary>
public sealed record EnvironmentSettings(string Name, string Host, string ClientId, string ClientSecret, string Username, string Password);

public static class Settings
{
    /// <summary>
    /// Reads appsettings.json, then appsettings.local.json on top of it (keep secrets in the local file; it is git-ignored).
    /// Anything still empty is asked for at the prompt, so the password never has to be stored.
    /// </summary>
    public static EnvironmentSettings Load(string? envName)
    {
        var root = ReadJson("appsettings.json");
        var local = ReadJson("appsettings.local.json");
        root.Merge(local, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });

        var name = envName ?? root.Value<string>("Default")
            ?? throw new InvalidOperationException("Pass --env=<name> or set \"Default\" in appsettings.json.");

        var env = root["Environments"]?[name] as JObject
            ?? throw new InvalidOperationException($"Environment '{name}' is not in appsettings.json.");

        string Get(string key, bool secret = false)
        {
            var value = env.Value<string>(key);
            return string.IsNullOrWhiteSpace(value) ? Prompt($"{name} {key}", secret) : value;
        }

        return new EnvironmentSettings(
            name,
            Get("Host").TrimEnd('/'),
            Get("ClientId"),
            Get("ClientSecret", secret: true),
            Get("Username"),
            Get("Password", secret: true));
    }

    public static IWebMClient CreateClient(EnvironmentSettings env)
    {
        var auth = new OAuthPasswordGrant
        {
            ClientId = env.ClientId,
            ClientSecret = env.ClientSecret,
            UserName = env.Username,
            Password = env.Password
        };
        return MClientFactory.CreateMClient(new Uri(env.Host), auth);
    }

    private static JObject ReadJson(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        return File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
    }

    private static string Prompt(string label, bool secret)
    {
        Console.Write($"{label}: ");
        if (!secret)
            return Console.ReadLine()?.Trim() ?? "";

        var chars = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); continue; }
            if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
        }
        Console.WriteLine();
        return new string(chars.ToArray());
    }
}
