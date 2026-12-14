using System;
using System.Collections.Generic;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal Views.TasksPage? ScriptEditor { get; set; }
    internal List<Func<bool>> PendingScriptUndo { get; } = new();
    internal bool CanEditScripts => CanEdit && _pendingScriptStarts == 0 && !_applyingConfig && ScriptEditor?.HasUncommittedScriptEdit != true;

    internal bool SaveScriptEdit(TaskConfig? current, TaskConfig draft)
    {
        if (!CanEditScripts || !ScriptSetup.SaveEdit(Tasks, Config.Rdp.Channels, current, draft, SaveConfig, out var undo))
        {
            Config.Tasks = new(Tasks);
            return false;
        }
        bool Undo()
        {
            if (!CanEditScripts || ScriptTransferGate.Busy) return false;
            var ok = undo();
            if (!ok) Config.Tasks = new(Tasks);
            RefreshChannelScopes();
            ScriptEditor?.ScriptEditSaved(null);
            return ok;
        }
        RefreshChannelScopes();
        RecordScriptUndo(Undo);
        return true;
    }

    internal void RecordScriptUndo(Func<bool> undo)
    {
        if (ScriptEditor is { } editor) editor.ScriptEditSaved(undo);
        else
        {
            if (PendingScriptUndo.Count >= 20) PendingScriptUndo.RemoveAt(0);
            PendingScriptUndo.Add(undo);
        }
    }

    internal bool TryUndoMcpTaskEdit(Func<bool> undo)
    {
        if (!CanEditScripts || ScriptTransferGate.Busy) return false;
        if (ScriptEditor is { } editor) return editor.TryUndoMcpTaskEdit(undo);
        if (PendingScriptUndo.Count == 0 || !ReferenceEquals(PendingScriptUndo[^1], undo) || !undo())
            return false;
        PendingScriptUndo.RemoveAt(PendingScriptUndo.Count - 1);
        return true;
    }

    internal event Action? McpPreferencesChanged;

    internal void PublishMcpPreferenceChanges(IEnumerable<string> keys)
    {
        var changed = new HashSet<string>(keys, StringComparer.Ordinal);
        if (changed.Contains("theme")) Views.SettingsPage.ApplyTheme(Config.Theme);
        if (changed.Contains("backdrop") || changed.Contains("backdropOpacity")) App.MainWindow?.ApplyBackdrop();
        McpPreferencesChanged?.Invoke();
    }
}
