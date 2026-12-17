using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

// Approval cards are live desktop UI and are not written to normal rollouts.
// Query accessibility without focusing the app or pressing a permission button.
internal static class DesktopPrompts
{
    private static readonly Condition Prompt = CreateCondition();
    private static int busy, waiting;
    private static long lastResult;

    private static Condition Names(params string[] names)
    {
        var options = new List<Condition>();
        foreach (string name in names)
            options.Add(new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase));
        return new OrCondition(options.ToArray());
    }

    private static Condition CreateCondition()
    {
        var action = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true),
            Names("允许一次","批准一次","仅本次允许","在此对话中允许","允许此对话","Allow once","Approve once",
                  "Allow this time","Allow for this chat","Allow for this conversation","Approve this session"));
        var status = Names("等待批准","正在等待批准","等待审批","正在等待你的回答","等待你的回答","等待回复",
                           "Waiting for approval","Awaiting approval","Waiting for your answer","Waiting for your response",
                           "Waiting for user input");
        return new OrCondition(action, status);
    }

    internal static bool NeedsUser()
    {
        // A busy renderer must not hold up journal changes or tray clicks.
        if (Interlocked.CompareExchange(ref busy, 1, 0) == 0)
            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    bool found = false;
                    foreach (IntPtr hwnd in CodexDesktop.MainWindows(true))
                    {
                        var app = AutomationElement.FromHandle(hwnd);
                        if (app != null && app.FindFirst(TreeScope.Descendants, Prompt) != null) { found = true; break; }
                    }
                    Volatile.Write(ref waiting, found ? 1 : 0);
                    Interlocked.Exchange(ref lastResult, DateTime.UtcNow.Ticks);
                }
                catch (ElementNotAvailableException) { }
                catch (COMException) { }
                catch (InvalidOperationException) { }
                catch (ArgumentException) { }
                finally { Volatile.Write(ref busy, 0); }
            });
        return Volatile.Read(ref waiting) != 0 &&
            DateTime.UtcNow.Ticks - Interlocked.Read(ref lastResult) < TimeSpan.FromSeconds(12).Ticks;
    }
}
