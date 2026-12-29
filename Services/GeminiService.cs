using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

public sealed class GeminiService : IDisposable
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(45) };

    public async Task<string> AskAsync(
        string apiKey,
        string model,
        IEnumerable<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Gemini API key belum diatur. Buka tab Pengaturan untuk memasukkannya.");

        string safeModel = string.IsNullOrWhiteSpace(model) ? "gemini-3.5-flash-lite" : model.Trim();
        string endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(safeModel)}:generateContent";

        // Build conversational contents (last 10 turns, skipping error bubbles)
        var recent = history
            .Where(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Text))
            .TakeLast(10)
            .ToList();

        var contents = new JsonArray();
        foreach (var msg in recent)
        {
            contents.Add(new JsonObject
            {
                ["role"] = msg.Role == "assistant" ? "model" : "user",
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = msg.Text }
                }
            });
        }

        var payload = new JsonObject
        {
            ["contents"] = contents,
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["text"] = "Kamu adalah asisten AI ringkas yang tinggal di Dynamic Island pada Windows. Berikan jawaban yang padat, jelas, langsung ke inti, dan mudah dibaca di panel kecil. Gunakan bahasa yang sama dengan pengguna."
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.7,
                ["maxOutputTokens"] = 1024
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-goog-api-key", apiKey.Trim());

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Permintaan ke Gemini timeout. Coba lagi sebentar.");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Tidak dapat terhubung ke Gemini API ({ex.Message}).");
        }

        using (response)
        {
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                string apiMessage = TryExtractErrorMessage(responseBody);
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest when apiMessage.Contains("API_KEY", StringComparison.OrdinalIgnoreCase)
                        => new InvalidOperationException("API key Gemini tidak valid. Periksa kembali di tab Pengaturan."),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        => new InvalidOperationException("Akses ditolak oleh Gemini API. Pastikan API key benar dan aktif."),
                    HttpStatusCode.NotFound
                        => new InvalidOperationException($"Model '{safeModel}' tidak ditemukan. Coba gunakan 'gemini-3.5-flash-lite'."),
                    HttpStatusCode.TooManyRequests
                        => new InvalidOperationException("Kuota / rate limit Gemini tercapai. Tunggu sebentar lalu coba lagi."),
                    _ => new InvalidOperationException(string.IsNullOrWhiteSpace(apiMessage)
                        ? $"Gemini API error ({(int)response.StatusCode})."
                        : apiMessage)
                };
            }

            return ExtractAnswerText(responseBody);
        }
    }

    private static string ExtractAnswerText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.GetArrayLength() == 0)
            {
                return "Tidak ada respons teks dari Gemini.";
            }

            var first = candidates[0];
            if (first.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts))
            {
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textEl))
                    {
                        sb.Append(textEl.GetString());
                    }
                }
                var text = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(text))
                    return text;
            }

            return "Respons kosong (mungkin diblokir oleh filter keamanan).";
        }
        catch (Exception ex)
        {
            return $"Gagal membaca respons Gemini: {ex.Message}";
        }
    }

    private static string TryExtractErrorMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("message", out var msg))
            {
                return msg.GetString() ?? string.Empty;
            }
        }
        catch { }
        return string.Empty;
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
