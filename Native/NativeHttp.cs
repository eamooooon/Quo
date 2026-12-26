using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexBar.Windows.Native;

/// Shared .NET SocketsHttpHandler-backed HttpClient for all native provider API calls.
/// Uses the OS system proxy, disables OCSP/CRL revocation blocks, and retries transient proxy/TLS resets.
public static class NativeHttp
{
    public static readonly HttpClient Shared = CreateClient();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(25),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseCookies = false,
            UseProxy = true,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            },
        };
        return new HttpClient(new TransientRetryHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    private sealed class TransientRetryHandler : DelegatingHandler
    {
        public TransientRetryHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Buffer request body once so retries can resend POST payloads cleanly.
            byte[]? bodyBytes = null;
            string? mediaType = null;
            if (request.Content != null)
            {
                bodyBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                mediaType = request.Content.Headers.ContentType?.MediaType;
            }

            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                var attemptReq = attempt == 1 ? request : CloneRequest(request, bodyBytes, mediaType);
                try
                {
                    return await base.SendAsync(attemptReq, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(350 * attempt, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (!ReferenceEquals(attemptReq, request))
                    {
                        attemptReq.Dispose();
                    }
                }
            }
        }

        private static HttpRequestMessage CloneRequest(HttpRequestMessage source, byte[]? bodyBytes, string? mediaType)
        {
            var clone = new HttpRequestMessage(source.Method, source.RequestUri)
            {
                Version = source.Version,
                VersionPolicy = source.VersionPolicy,
            };
            foreach (var header in source.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (bodyBytes != null)
            {
                clone.Content = new ByteArrayContent(bodyBytes);
                if (!string.IsNullOrEmpty(mediaType))
                {
                    clone.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
                }
            }
            return clone;
        }
    }

    public static string FormatException(Exception ex)
    {
        var inner = ex.InnerException;
        while (inner?.InnerException != null)
        {
            inner = inner.InnerException;
        }
        return inner != null && !string.IsNullOrWhiteSpace(inner.Message)
            ? $"{ex.Message} ({inner.Message})"
            : ex.Message;
    }

    public static JsonDocument? DecodeJwtPayload(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt))
        {
            return null;
        }
        var parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            var pad = payload.Length % 4;
            if (pad > 0)
            {
                payload += new string('=', 4 - pad);
            }
            var bytes = Convert.FromBase64String(payload);
            return JsonDocument.Parse(bytes);
        }
        catch
        {
            return null;
        }
    }

    public static string? ReadJwtString(string? jwt, params string[] keys)
    {
        using var doc = DecodeJwtPayload(jwt);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var key in keys)
        {
            if (doc.RootElement.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    return s;
                }
            }
        }
        return null;
    }

    public static string FormatResetDescription(DateTimeOffset resetAt)
    {
        var remaining = resetAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return "Resets soon";
        }
        if (remaining.TotalDays >= 1)
        {
            var days = (int)remaining.TotalDays;
            var hours = remaining.Hours;
            return hours > 0 ? $"Resets in {days}d {hours}h" : $"Resets in {days}d";
        }
        if (remaining.TotalHours >= 1)
        {
            var hours = (int)remaining.TotalHours;
            var mins = remaining.Minutes;
            return mins > 0 ? $"Resets in {hours}h {mins}m" : $"Resets in {hours}h";
        }
        var m = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        return $"Resets in {m}m";
    }

    public static string? CleanTrim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var s = value.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
        {
            s = s[1..^1].Trim();
        }
        return s.Length == 0 ? null : s;
    }

    public static double? ReadDouble(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop))
            {
                continue;
            }
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d) && double.IsFinite(d))
            {
                return d;
            }
            if (prop.ValueKind == JsonValueKind.String
                && double.TryParse(prop.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sd)
                && double.IsFinite(sd))
            {
                return sd;
            }
        }
        return null;
    }

    public static long? ReadInt64(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop))
            {
                continue;
            }
            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt64(out var l))
                {
                    return l;
                }
                if (prop.TryGetDouble(out var d) && double.IsFinite(d))
                {
                    return (long)Math.Round(d);
                }
            }
            if (prop.ValueKind == JsonValueKind.String)
            {
                var s = prop.GetString();
                if (long.TryParse(s, out var sl))
                {
                    return sl;
                }
                if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sd)
                    && double.IsFinite(sd))
                {
                    return (long)Math.Round(sd);
                }
            }
        }
        return null;
    }

    public static string? ReadString(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var s = prop.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    return s;
                }
            }
        }
        return null;
    }

    public static bool? ReadBool(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
                if (prop.ValueKind == JsonValueKind.False)
                {
                    return false;
                }
            }
        }
        return null;
    }
}
