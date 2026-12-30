using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CodexBar.Windows.Native;

namespace CodexBar.Windows.Data;

/// Native Google loopback OAuth login for Antigravity: receives the redirect on 127.0.0.1 and exchanges the code
/// directly in-process via AntigravityApiClient without spawning the Swift CLI.
public static class AntigravityLogin
{
    public sealed record Result(bool Success, string? Email, AntigravityApiClient.OAuthCredentials? Credentials, string? Error);

    public static async Task<Result> RunAsync(TimeSpan timeout, Action<string>? onAuthUrlReady = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://127.0.0.1:{port}/callback";
            var state = Guid.NewGuid().ToString("N");

            var url = AntigravityApiClient.BuildAuthorizeUrl(redirect, state, out var urlError);
            if (url == null)
            {
                return new Result(false, null, null, urlError ?? "Antigravity OAuth client is not configured.");
            }
            onAuthUrlReady?.Invoke(url);

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            using var timeoutSource = new CancellationTokenSource(timeout);
            var callback = await WaitForCallbackAsync(listener, state, timeoutSource.Token);
            if (callback.Error != null)
            {
                return new Result(false, null, null, callback.Error == "access_denied" ? null : callback.Error);
            }

            var exchange = await AntigravityApiClient.ExchangeCodeAsync(callback.Code!, redirect, timeoutSource.Token);
            return new Result(exchange.Success, string.IsNullOrWhiteSpace(exchange.Email) ? null : exchange.Email, exchange.Credentials, exchange.Error);
        }
        catch (OperationCanceledException)
        {
            return new Result(false, null, null, Localization.L("Antigravity login timed out"));
        }
        catch (Exception error) when (error is SocketException or IOException or System.ComponentModel.Win32Exception)
        {
            return new Result(false, null, null, error.Message);
        }
        finally
        {
            listener.Stop();
        }
    }

    private sealed record Callback(string? Code, string? Error);

    /// Serves requests until one hits `/callback`; stray requests (favicon, probes) get a 404 and are ignored.
    private static async Task<Callback> WaitForCallbackAsync(TcpListener listener, string state, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            await using var stream = client.GetStream();
            var requestLine = await ReadRequestLineAsync(stream, token);
            var target = requestLine?.Split(' ') is { Length: >= 2 } parts ? parts[1] : null;
            if (target == null || !Uri.TryCreate("http://127.0.0.1" + target, UriKind.Absolute, out var uri)
                || uri.AbsolutePath != "/callback")
            {
                await RespondAsync(stream, "404 Not Found", "Not Found", "", token);
                continue;
            }

            var query = ParseQuery(uri.Query);
            query.TryGetValue("code", out var code);
            query.TryGetValue("error", out var error);
            query.TryGetValue("state", out var returnedState);
            if (returnedState != state)
            {
                error = "Google login state mismatch.";
            }
            else if (error == null && string.IsNullOrWhiteSpace(code))
            {
                error = "Google login did not return an authorization code.";
            }

            var ok = error == null;
            await RespondAsync(
                stream,
                ok ? "200 OK" : "400 Bad Request",
                Localization.L(ok ? "windows_login_page_success" : "windows_login_page_failed"),
                Localization.L(ok ? "windows_login_page_success_detail" : "windows_login_page_failed_detail"),
                token);
            return new Callback(code, error);
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), token);
            if (read == 0)
            {
                break;
            }
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return text[..text.IndexOf("\r\n", StringComparison.Ordinal)];
            }
        }
        var partial = Encoding.ASCII.GetString(buffer, 0, total);
        var end = partial.IndexOf("\r\n", StringComparison.Ordinal);
        return end > 0 ? partial[..end] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string title, string detail, CancellationToken token)
    {
        var html = "<html><body style=\"font-family: 'Segoe UI', sans-serif; padding: 32px; text-align: center;\">"
            + $"<h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(detail)}</p></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((separator < 0 ? pair : pair[..separator]).Replace('+', ' '));
            var value = separator < 0 ? "" : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            values.TryAdd(key, value);
        }
        return values;
    }
}
