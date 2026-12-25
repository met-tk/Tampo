using System;
using System.Threading.Tasks;

namespace NihongoVocab.Services;

/// <summary>
/// Routes a middle click on a word item to the in-app standalone Yomitan window
/// when the user has enabled the preference.
/// </summary>
public static class MiddleClickLookupService
{
    private const string PreferenceKey = "Yomitan_MiddleClickLookup";

    public static bool IsEnabled
        => UserPreferenceService.Instance.GetBool(PreferenceKey, false);

    public static Task SetEnabledAsync(bool enabled)
    {
        UserPreferenceService.Instance.SetBool(PreferenceKey, enabled);
        return Task.CompletedTask;
    }

    public static bool TryOpen(string? word)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(word))
        {
            return false;
        }

        var mainWindow = App.MainWindowInstance;
        if (mainWindow is null)
        {
            return false;
        }

        mainWindow.OpenYomitanLookupWindow(word.Trim());
        return true;
    }
}
