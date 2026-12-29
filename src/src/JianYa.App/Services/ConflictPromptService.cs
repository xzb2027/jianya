using System;
using System.Linq;
using System.Windows;
using JianYa.App.Dialogs;
using JianYa.Core.Engine;

namespace JianYa.App.Services;

/// <summary>
/// 「逐项询问」覆盖策略的公用冲突询问器：工作线程回调 → 切回 UI 线程弹 ConflictDialog。
/// 主界面用主窗口做兜底 owner；右键无主界面命令通过当前可见的 ProgressDialog 拿 owner（没有则居中独立显示）。
/// </summary>
internal static class ConflictPromptService
{
    public static Func<ConflictPrompt, ConflictDecision> Create(Window? fallbackOwner)
    {
        ConflictDecision? bulk = null;
        return prompt =>
        {
            if (bulk.HasValue) return bulk.Value;
            ConflictDecision decision = ConflictDecision.Cancel;
            bool applyAll = false;
            Application? app = Application.Current;
            if (app?.Dispatcher != null)
            {
                app.Dispatcher.Invoke(() =>
                {
                    Window? owner = app.Windows.OfType<ProgressDialog>().FirstOrDefault(w => w.IsVisible);
                    if (owner == null && fallbackOwner != null && fallbackOwner.IsVisible) owner = fallbackOwner;
                    var dlg = new ConflictDialog(prompt);
                    DialogHost.Prepare(dlg, owner);
                    if (dlg.ShowDialog() == true)
                    {
                        decision = dlg.Decision;
                        applyAll = dlg.ApplyToAll;
                    }
                    else
                    {
                        decision = ConflictDecision.Cancel;
                    }
                });
            }
            if (applyAll && decision != ConflictDecision.Cancel) bulk = decision;
            return decision;
        };
    }
}