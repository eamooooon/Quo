using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace CodexBar.Windows.Platform;

/// Watches Windows foreground window switches via `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)`
/// and maps the active application to a CodexBar provider id (e.g. cursor, antigravity, codex, claude).
public sealed class ActiveAppWatcher : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly NativeMethods.WinEventDelegate hookDelegate;
    private IntPtr hookHandle;
    private string? lastMatchedProvider;

    public ActiveAppWatcher(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        this.hookDelegate = this.OnWinEvent;
    }

    public event Action<string>? ProviderDetected;

    public string? LastMatchedProvider => this.lastMatchedProvider;

    public void Start()
    {
        if (this.hookHandle != IntPtr.Zero)
        {
            return;
        }
        this.hookHandle = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            this.hookDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        this.ProbeForeground();
    }

    public void Stop()
    {
        if (this.hookHandle != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(this.hookHandle);
            this.hookHandle = IntPtr.Zero;
        }
    }

    public void ProbeForeground()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd != IntPtr.Zero)
        {
            this.InspectWindow(hwnd);
        }
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (hwnd != IntPtr.Zero)
        {
            this.InspectWindow(hwnd);
        }
    }

    private void InspectWindow(IntPtr hwnd)
    {
        var provider = DetectProvider(hwnd);
        if (provider == null || string.Equals(provider, this.lastMatchedProvider, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        this.lastMatchedProvider = provider;
        this.dispatcher.BeginInvoke(() => this.ProviderDetected?.Invoke(provider));
    }

    private static string? DetectProvider(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
        {
            return null;
        }
        string? processName = null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            var matched = MatchProcessName(processName);
            if (matched != null)
            {
                return matched;
            }
        }

        // Fallback to window title for terminal sessions running codex / claude / gemini CLIs or web dashboards.
        var title = ReadWindowTitle(hwnd);
        if (!string.IsNullOrWhiteSpace(title))
        {
            return MatchWindowTitle(title, processName);
        }
        return null;
    }

    private static string? MatchProcessName(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        if (lower.Contains("antigravity"))
        {
            return "antigravity";
        }
        if (lower == "cursor" || lower.StartsWith("cursor-", StringComparison.Ordinal))
        {
            return "cursor";
        }
        if (lower == "codex" || lower.StartsWith("codex-", StringComparison.Ordinal))
        {
            return "codex";
        }
        if (lower == "claude" || lower.StartsWith("claude-", StringComparison.Ordinal))
        {
            return "claude";
        }
        if (lower.Contains("windsurf"))
        {
            return "windsurf";
        }
        if (lower == "zed")
        {
            return "zed";
        }
        return null;
    }

    private static string? MatchWindowTitle(string title, string? processName)
    {
        var lower = title.ToLowerInvariant();
        // Skip CodexBar itself so clicking our own settings/menu does not hijack detection.
        if (string.Equals(processName, "Quo", StringComparison.OrdinalIgnoreCase)
            || string.Equals(processName, "CodexBar", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (lower.Contains("antigravity"))
        {
            return "antigravity";
        }
        if (lower.Contains("codex"))
        {
            return "codex";
        }
        if (lower.Contains("claude code") || lower.Contains("claude.ai"))
        {
            return "claude";
        }
        if (lower.Contains("deepseek"))
        {
            return "deepseek";
        }
        if (lower.Contains("gemini"))
        {
            return "gemini";
        }
        return null;
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var length = NativeMethods.GetWindowTextLengthW(hwnd);
        if (length <= 0)
        {
            return "";
        }
        var buffer = new StringBuilder(Math.Min(length + 1, 256));
        NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    public void Dispose() => this.Stop();
}
