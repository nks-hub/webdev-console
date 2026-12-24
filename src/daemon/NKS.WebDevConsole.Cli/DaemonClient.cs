using System.Net.Http.Json;
using System.Text.Json;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Cli;

public sealed class DaemonClient : IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(100);

    private readonly HttpClient _http;
    private string? _baseUrl;

    public DaemonClient()
    {
        // No overall limit: installs, imports, exports and backups can run for
        // many minutes, and giving up here would cancel them in the daemon.
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        // Lets the daemon label what this CLI changes in the Overview activity feed.
        _http.DefaultRequestHeaders.Add("X-Wdc-Client", "cli");
    }

    public bool Connect()
    {
        var portFile = WdcPaths.PortFile;
        if (!File.Exists(portFile)) return false;
        // On Unix the daemon creates this file 0600 in the shared temp dir. A
        // file that group/others can access was not written by our daemon
        // (another user can pre-create it and capture our requests), so skip it.
        if (!OperatingSystem.IsWindows()
            && (File.GetUnixFileMode(portFile) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
            return false;

        var lines = File.ReadAllLines(portFile);
        if (lines.Length < 2) return false;

        _baseUrl = $"http://localhost:{lines[0]}";
        _http.DefaultRequestHeaders.Authorization = new("Bearer", lines[1]);
        return true;
    }

    public async Task<T?> GetAsync<T>(string path)
    {
        // `using` so the HttpResponseMessage (headers + content stream) is
        // released immediately instead of waiting for finalization. Matters
        // for long-running CLI invocations like `wdc watch` that poll.
        using var timeout = new CancellationTokenSource(ReadTimeout);
        using var response = await _http.GetAsync($"{_baseUrl}{path}", timeout.Token);
        await ThrowIfFailedAsync(response);
        return await response.Content.ReadFromJsonAsync<T>(timeout.Token);
    }

    public async Task<JsonElement> GetJsonAsync(string path)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        using var response = await _http.GetAsync($"{_baseUrl}{path}", timeout.Token);
        await ThrowIfFailedAsync(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
    }

    /// <summary>GET that returns status and body instead of throwing, so the caller can show the daemon's reason.</summary>
    public async Task<(int Status, string Body)> GetRawAsync(string path)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        using var response = await _http.GetAsync($"{_baseUrl}{path}", timeout.Token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
    }

    /// <summary>
    /// Streams a response body to a file. The file appears under its final
    /// name only when it is complete. Returns the error body on failure.
    /// </summary>
    public async Task<(int Status, string? Error)> DownloadAsync(string path, string file, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"{_baseUrl}{path}", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        var partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            await using (var target = File.Create(partial))
                await response.Content.CopyToAsync(target, ct);
            File.Move(partial, file, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
        return ((int)response.StatusCode, null);
    }

    public async Task<JsonElement> PostAsync(string path, HttpContent? content = null)
    {
        using var response = await _http.PostAsync($"{_baseUrl}{path}", content);
        await ThrowIfFailedAsync(response);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>
    /// POST that returns status and body instead of throwing, for proxied
    /// calls whose error body carries the reason (sync push/pull).
    /// </summary>
    public async Task<(int Status, string Body)> PostRawAsync(string path, HttpContent? content = null)
    {
        using var response = await _http.PostAsync($"{_baseUrl}{path}", content);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>PUT that returns status and body instead of throwing.</summary>
    public async Task<(int Status, string Body)> PutRawAsync(string path, HttpContent content)
    {
        using var response = await _http.PutAsync($"{_baseUrl}{path}", content);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public async Task<JsonElement> PutAsync(string path, HttpContent? content = null)
    {
        using var response = await _http.PutAsync($"{_baseUrl}{path}", content ?? new StringContent(""));
        await ThrowIfFailedAsync(response);
        // Match the GET/POST shape: ReadFromJsonAsync<JsonElement> deep-copies
        // the element out of the parser's buffer so callers can outlive it.
        // The previous `JsonDocument.ParseAsync(...).ContinueWith(t => t.Result.RootElement)`
        // returned an element that still referenced the now-disposed parser
        // buffer — use-after-free hazard on any caller that held the element.
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task DeleteAsync(string path)
    {
        // Callers consistently discard the response (e.g. `await client.DeleteAsync(path)`
        // without capturing), so returning HttpResponseMessage leaked
        // the handle on every delete. Swallow the response internally
        // once we've confirmed success — if a future caller needs the
        // body, add a sibling helper rather than reintroducing the leak.
        using var response = await _http.DeleteAsync($"{_baseUrl}{path}");
        await ThrowIfFailedAsync(response);
    }

    /// <summary>DELETE that returns status and body instead of throwing.</summary>
    public async Task<(int Status, string Body)> DeleteRawAsync(string path)
    {
        using var response = await _http.DeleteAsync($"{_baseUrl}{path}");
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Whether a WDC daemon answers on the port of the port file, which outlives a killed daemon.</summary>
    public async Task<bool> IsAliveAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return (await _http.GetFromJsonAsync<JsonElement>($"{_baseUrl}/healthz", timeout.Token))
                .TryGetProperty("service", out var service) && service.GetString() == "nks-wdc-daemon";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException(ErrorText((int)response.StatusCode, body), null, response.StatusCode);
    }

    /// <summary>The daemon explains a refusal in its JSON body; <c>detail</c> is the longer text.</summary>
    public static string ErrorText(int status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            foreach (var key in new[] { "detail", "error", "title" })
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(key, out var v)
                    && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text)
                    return text;
        }
        catch (JsonException) { /* not JSON, fall back to the status */ }
        return $"HTTP {status}";
    }

    public bool IsConnected => _baseUrl != null;
    public void Dispose() => _http.Dispose();
}
