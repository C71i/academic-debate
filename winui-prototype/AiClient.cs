using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AcademicDebate.WinUI;

internal sealed record AiReply(string Text, int? InputTokens, int? OutputTokens);

internal static class AiClient
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(90) };
    public static string DataDirectory { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom");
    private static string KeyDirectory => Path.Combine(DataDirectory, "keys");

    public static string ReadKey(long id)
    {
        var path = Path.Combine(KeyDirectory, $"{id}.bin");
        return File.Exists(path) ? Encoding.UTF8.GetString(Protect(File.ReadAllBytes(path), false)) : "";
    }

    public static string ReadKey(Agent agent) =>
        string.IsNullOrWhiteSpace(agent.KeyReference) ? ReadKey(agent.Id) : ReadReferenceKey(agent.KeyReference);

    public static void SaveKey(long id, string value)
    {
        Directory.CreateDirectory(KeyDirectory);
        var path = Path.Combine(KeyDirectory, $"{id}.bin");
        if (string.IsNullOrEmpty(value)) { if (File.Exists(path)) File.Delete(path); return; }
        var protectedBytes = Protect(Encoding.UTF8.GetBytes(value), true);
        var temporary = path + ".tmp"; File.WriteAllBytes(temporary, protectedBytes); File.Move(temporary, path, true);
        if (ReadKey(id) != value) throw new IOException("密钥写入后无法读回。");
    }

    public static void SaveKey(Agent agent, string value)
    {
        if (string.IsNullOrWhiteSpace(agent.KeyReference))
        {
            SaveKey(agent.Id, value);
            return;
        }
        Directory.CreateDirectory(KeyDirectory);
        var path = Path.Combine(KeyDirectory, $"{agent.KeyReference}.bin");
        if (string.IsNullOrEmpty(value)) { if (File.Exists(path)) File.Delete(path); return; }
        var protectedBytes = Protect(Encoding.UTF8.GetBytes(value), true);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, protectedBytes);
        File.Move(temporary, path, true);
        if (ReadReferenceKey(agent.KeyReference) != value) throw new IOException("讨论专属密钥写入后无法读回。");
    }

    private static string ReadReferenceKey(string reference)
    {
        var path = Path.Combine(KeyDirectory, $"{reference}.bin");
        return File.Exists(path) ? Encoding.UTF8.GetString(Protect(File.ReadAllBytes(path), false)) : "";
    }

    public static void CopyRoomKeys(long sourceRoomId, long targetRoomId)
    {
        if (!Directory.Exists(KeyDirectory)) return;
        var prefix = $"room-{sourceRoomId}-";
        foreach (var source in Directory.EnumerateFiles(KeyDirectory, $"{prefix}*.bin"))
        {
            var suffix = Path.GetFileName(source)[prefix.Length..];
            File.Copy(source, Path.Combine(KeyDirectory, $"room-{targetRoomId}-{suffix}"), true);
        }
    }

    public static async Task<IReadOnlyList<string>> ModelsAsync(string endpoint, string key, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Base(endpoint) + "/models");
        SetAuthorization(request, key);
        using var response = await Client.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"模型列表返回 HTTP {(int)response.StatusCode}：{payload[..Math.Min(500, payload.Length)]}");
        using var json = JsonDocument.Parse(payload);
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("服务未返回兼容模型列表。");
        return data.EnumerateArray().Where(item => item.TryGetProperty("id", out _)).Select(item => item.GetProperty("id").GetString() ?? "").Where(id => id.Length > 0).Order().ToArray();
    }

    public static async Task<AiReply> CompleteAsync(Agent agent, IReadOnlyList<(string Role, string Content)> messages, int maxTokens, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agent.Model) || string.IsNullOrWhiteSpace(agent.Endpoint)) throw new InvalidOperationException($"请先配置 {agent.Name} 的服务地址和模型。");
        var body = new
        {
            model = agent.Model,
            messages = messages.Select(message => new { role = message.Role, content = message.Content }),
            max_tokens = maxTokens,
            temperature = Math.Clamp(agent.Temperature, 0, 1.5),
            stream = false
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Base(agent.Endpoint) + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        SetAuthorization(request, ReadKey(agent));
        using var response = await Client.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{agent.Name}：HTTP {(int)response.StatusCode}，{payload[..Math.Min(700, payload.Length)]}");
        using var json = JsonDocument.Parse(payload);
        var text = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
        var content = text.ValueKind == JsonValueKind.String ? text.GetString() : "";
        if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException($"{agent.Name}：API 响应不含文本内容。");
        var usage = json.RootElement.TryGetProperty("usage", out var usageElement) ? usageElement : default;
        return new AiReply(content.Trim(), ReadInt(usage, "prompt_tokens", "input_tokens"), ReadInt(usage, "completion_tokens", "output_tokens"));
    }

    private static int? ReadInt(JsonElement usage, string first, string second)
    {
        if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(first, out var value) && value.TryGetInt32(out var result)) return result;
        if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(second, out value) && value.TryGetInt32(out result)) return result;
        return null;
    }

    private static string Base(string endpoint)
    {
        var uri = new Uri(endpoint.Trim().TrimEnd('/'));
        if (uri.Scheme is not ("https" or "http") || (uri.Scheme == "http" && uri.Host is not ("localhost" or "127.0.0.1" or "::1")))
            throw new InvalidOperationException("API 地址须使用 HTTPS；本机服务可使用 HTTP。");
        return uri.AbsoluteUri.TrimEnd('/').Replace("/chat/completions", "", StringComparison.OrdinalIgnoreCase);
    }

    private static void SetAuthorization(HttpRequestMessage request, string key)
    {
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    private static byte[] Protect(byte[] data, bool encrypt)
    {
        var inputBuffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, inputBuffer, data.Length);
            var input = new Blob { Size = data.Length, Data = inputBuffer };
            Blob output;
            var success = encrypt
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!success) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, output.Size); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(inputBuffer); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
