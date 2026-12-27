using System;
using System.IO;
using System.Security;
using System.Windows;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace CodexBar.Windows.Platform;

/// Sends native Windows 10/11 Toast notifications under Quo's own AppUserModelID so the notification header
/// displays Quo's app icon instead of the dynamic progress-bar tray icon.
public static class ToastNotifications
{
    private const string AppUserModelId = "Quo.App";
    private static bool registered;

    private static string IconCachePath => Path.Combine(AppSettings.Directory, "Quo.png");

    private static void EnsureRegistered()
    {
        if (registered)
        {
            return;
        }
        registered = true;
        try
        {
            var iconPath = IconCachePath;
            var dir = Path.GetDirectoryName(iconPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (!File.Exists(iconPath) || new FileInfo(iconPath).Length == 0)
            {
                var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Quo.png"));
                if (streamInfo?.Stream != null)
                {
                    using var src = streamInfo.Stream;
                    using var dst = File.Create(iconPath);
                    src.CopyTo(dst);
                }
            }

            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
            key?.SetValue("DisplayName", "Quo", RegistryValueKind.String);
            if (File.Exists(iconPath))
            {
                key?.SetValue("IconUri", iconPath, RegistryValueKind.String);
                key?.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);
            }
        }
        catch
        {
        }
    }

    public static void Show(string title, string message, Action? fallback = null)
    {
        try
        {
            EnsureRegistered();
            var safeTitle = SecurityElement.Escape(title) ?? "";
            var safeMessage = SecurityElement.Escape(message) ?? "";
            var xml = $"<toast><visual><binding template=\"ToastGeneric\"><text>{safeTitle}</text><text>{safeMessage}</text></binding></visual></toast>";
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var toast = new ToastNotification(doc);
            ToastNotificationManager.CreateToastNotifier(AppUserModelId).Show(toast);
        }
        catch
        {
            fallback?.Invoke();
        }
    }
}
