using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace NihongoVocab.Installer
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            string processName = Process.GetCurrentProcess().ProcessName;
            bool isUpdate = e.Args.Any(a => string.Equals(a, "--update", StringComparison.OrdinalIgnoreCase));
            bool isUninstall = e.Args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase))
                               || processName.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isQuiet = e.Args.Any(a => string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase));

            if (isUpdate && isQuiet)
            {
                int exitCode = SilentUpdater.Run(e.Args);
                Shutdown(exitCode);
                return;
            }

            if (!isQuiet)
            {
                ApplySystemTheme();
            }

            if (isUninstall)
            {
                var uninstallWnd = new UninstallWindow(isQuiet);
                if (isQuiet)
                {
                    uninstallWnd.RunQuietAndShutdown();
                }
                else
                {
                    uninstallWnd.Show();
                }
            }
            else
            {
                var installWnd = new MainWindow();
                installWnd.Show();
            }
        }

        private void ApplySystemTheme()
        {
            bool isDark = DetectSystemDarkTheme();
            void SetBrush(string key, string hex)
            {
                var color = (Color)ColorConverter.ConvertFromString(hex)!;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                Resources[key] = brush;
            }

            if (isDark)
            {
                SetBrush("WindowBackgroundBrush", "#141416");
                SetBrush("WindowBorderBrush", "#2E2E34");
                SetBrush("CardBackgroundBrush", "#1C1C20");
                SetBrush("CardBorderBrush", "#2E2E34");
                SetBrush("IconWellBackgroundBrush", "#232328");

                SetBrush("AccentBrush", "#F4F4F5");
                SetBrush("AccentHoverBrush", "#E4E4E7");
                SetBrush("AccentPressedBrush", "#D4D4D8");
                SetBrush("AccentForegroundBrush", "#111111");

                SetBrush("SuccessBrush", "#4ADE80");
                SetBrush("SuccessSoftBrush", "#10291B");
                SetBrush("SuccessBorderBrush", "#1E4D32");

                SetBrush("WarningBrush", "#FBBF24");
                SetBrush("WarningSoftBrush", "#2B2110");
                SetBrush("WarningBorderBrush", "#523B17");

                SetBrush("InfoBrush", "#F4F4F5");
                SetBrush("InfoSoftBrush", "#222226");
                SetBrush("InfoBorderBrush", "#3A3A40");

                SetBrush("DangerBrush", "#F87171");
                SetBrush("DangerHoverBrush", "#EF4444");
                SetBrush("DangerSoftBrush", "#2D1517");

                SetBrush("SecondaryButtonBackgroundBrush", "#222226");
                SetBrush("SecondaryButtonBorderBrush", "#323238");
                SetBrush("SecondaryButtonHoverBrush", "#2C2C32");

                SetBrush("TextPrimaryBrush", "#F4F4F5");
                SetBrush("TextSecondaryBrush", "#A1A1AA");
                SetBrush("TextTertiaryBrush", "#71717A");

                SetBrush("InputBackgroundBrush", "#18181B");
                SetBrush("InputBorderBrush", "#323238");
                SetBrush("ProgressTrackBrush", "#2A2A30");
                SetBrush("CaptionHoverBrush", "#27272A");
            }
            else
            {
                SetBrush("WindowBackgroundBrush", "#FFFFFF");
                SetBrush("WindowBorderBrush", "#DCDCE2");
                SetBrush("CardBackgroundBrush", "#F7F7F9");
                SetBrush("CardBorderBrush", "#E4E4E9");
                SetBrush("IconWellBackgroundBrush", "#F4F4F6");

                SetBrush("AccentBrush", "#18181B");
                SetBrush("AccentHoverBrush", "#27272A");
                SetBrush("AccentPressedBrush", "#09090B");
                SetBrush("AccentForegroundBrush", "#FFFFFF");

                SetBrush("SuccessBrush", "#15803D");
                SetBrush("SuccessSoftBrush", "#F0FDF4");
                SetBrush("SuccessBorderBrush", "#BBF7D0");

                SetBrush("WarningBrush", "#B45309");
                SetBrush("WarningSoftBrush", "#FFFBEB");
                SetBrush("WarningBorderBrush", "#FDE68A");

                SetBrush("InfoBrush", "#18181B");
                SetBrush("InfoSoftBrush", "#F4F4F5");
                SetBrush("InfoBorderBrush", "#D4D4D8");

                SetBrush("DangerBrush", "#DC2626");
                SetBrush("DangerHoverBrush", "#B91C1C");
                SetBrush("DangerSoftBrush", "#FEF2F2");

                SetBrush("SecondaryButtonBackgroundBrush", "#F4F4F5");
                SetBrush("SecondaryButtonBorderBrush", "#E4E4E7");
                SetBrush("SecondaryButtonHoverBrush", "#E4E4E7");

                SetBrush("TextPrimaryBrush", "#111113");
                SetBrush("TextSecondaryBrush", "#52525B");
                SetBrush("TextTertiaryBrush", "#71717A");

                SetBrush("InputBackgroundBrush", "#FFFFFF");
                SetBrush("InputBorderBrush", "#D4D4D8");
                SetBrush("ProgressTrackBrush", "#E4E4E7");
                SetBrush("CaptionHoverBrush", "#F4F4F5");
            }
        }

        private static bool DetectSystemDarkTheme()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int value)
                    return value == 0;
            }
            catch { }
            return false;
        }
    }
}
