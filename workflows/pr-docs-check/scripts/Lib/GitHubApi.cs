using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcadeSkills.PrDocsCheck;

public static class GitHubApi
{
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static JsonNode? Get(string endpoint, string? token = null)
    {
        var paginated = endpoint.Contains("per_page=100", StringComparison.Ordinal);
        var startInfo = new ProcessStartInfo("gh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("api");
        startInfo.ArgumentList.Add("--method");
        startInfo.ArgumentList.Add("GET");
        if (paginated)
        {
            startInfo.ArgumentList.Add("--paginate");
            startInfo.ArgumentList.Add("--slurp");
        }
        startInfo.ArgumentList.Add(endpoint);
        if (!string.IsNullOrEmpty(token))
            startInfo.Environment["GH_TOKEN"] = token;

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start gh CLI.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            if (!paginated && stderr.Contains("HTTP 404", StringComparison.Ordinal))
                return null;
            throw new InvalidOperationException($"GitHub API read failed: {stderr.Trim()}");
        }

        var payload = JsonNode.Parse(stdout);
        if (!paginated)
            return payload;

        var flattened = new JsonArray();
        if (payload is JsonArray pages)
        {
            foreach (var page in pages)
            {
                if (page is JsonArray items)
                {
                    foreach (var item in items)
                        flattened.Add(item?.DeepClone());
                }
            }
        }
        return flattened;
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static JsonNode? Send(string method, string endpoint, JsonNode body, string? token = null)
    {
        var startInfo = new ProcessStartInfo("gh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("api");
        startInfo.ArgumentList.Add("--method");
        startInfo.ArgumentList.Add(method);
        startInfo.ArgumentList.Add(endpoint);
        startInfo.ArgumentList.Add("--input");
        startInfo.ArgumentList.Add("-");
        if (!string.IsNullOrEmpty(token))
            startInfo.Environment["GH_TOKEN"] = token;

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start gh CLI.");
        process.StandardInput.Write(body.ToJsonString());
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"GitHub API {method} {endpoint} failed: {stderr.Trim()}");
        return string.IsNullOrWhiteSpace(stdout) ? null : JsonNode.Parse(stdout);
    }

    public static void WriteJson(string path, JsonNode payload)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, payload.ToJsonString(JsonOptions) + "\n", new UTF8Encoding(false));
    }

    public static JsonNode? ParseJsonFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"File not found: {path}.", path);
        return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
    }
}
