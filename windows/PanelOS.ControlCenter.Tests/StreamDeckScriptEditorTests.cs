using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelOS.ControlCenter.ViewModels;
using PanelOS.Windows.StreamDeck;

namespace PanelOS.ControlCenter.Tests;

/// <summary>"Leave running" is confirmed for one script and is visible on the button; "stop scripts" is a button kind.</summary>
[TestClass]
public sealed class StreamDeckScriptEditorTests
{
    private static (StreamDeckButtonEditorViewModel Editor, LaunchApplicationAction Action) Create(string path = @"C:\scripts\a.bat")
    {
        var action = new LaunchApplicationAction { ExecutablePath = path, Arguments = "um", WorkingDirectory = @"C:\scripts" };
        var button = new StreamDeckButton { Id = "b", Action = action };
        return (new StreamDeckButtonEditorViewModel(button), action);
    }

    [TestMethod]
    public void Changing_the_path_arguments_or_folder_turns_keep_running_off_and_needs_a_new_confirmation()
    {
        foreach (var change in new Action<StreamDeckButtonEditorViewModel>[]
                 {
                     e => e.ExecutablePath = @"C:\scripts\other.bat",
                     e => e.Arguments = "dois",
                     e => e.WorkingDirectory = @"C:\elsewhere",
                 })
        {
            var (editor, action) = Create();
            Assert.IsTrue(editor.IsScript);
            editor.KeepRunning = true;
            Assert.IsTrue(editor.KeepRunning);
            Assert.IsTrue(action.IsKeepRunningConfirmed);

            change(editor);

            Assert.IsFalse(editor.KeepRunning, "the editor shows it off");
            Assert.IsFalse(action.KeepRunning, "and the stored flag is cleared, not just ignored");
            Assert.IsNull(action.KeepRunningConfirmedFor);

            editor.KeepRunning = true; // the user ticks it again for the new script
            Assert.IsTrue(action.IsKeepRunningConfirmed);
        }
    }

    [TestMethod]
    public void Writing_the_same_value_back_does_not_drop_the_confirmation()
    {
        var (editor, action) = Create();
        editor.KeepRunning = true;
        editor.ExecutablePath = @"C:\scripts\a.bat";
        editor.Arguments = "um";
        Assert.IsTrue(action.IsKeepRunningConfirmed);
    }

    [TestMethod]
    public void A_button_left_running_is_marked_in_the_grid_and_the_stop_kind_is_selectable()
    {
        var (editor, action) = Create();
        var plain = PanelActionDescriber.Describe(action);
        editor.KeepRunning = true;
        var marked = PanelActionDescriber.Describe(action);
        StringAssert.StartsWith(marked, plain);
        Assert.AreNotEqual(plain, marked);
        StringAssert.Contains(marked, "rodando");
        Assert.AreEqual(plain, PanelActionDescriber.Describe(new LaunchApplicationAction { ExecutablePath = action.ExecutablePath, KeepRunning = true }), "a bare flag (not confirmed for this script) shows no mark");

        var stopButton = new StreamDeckButton { Id = "s", Action = new LaunchApplicationAction { ExecutablePath = "C:/x.bat" } };
        var stopEditor = new StreamDeckButtonEditorViewModel(stopButton);
        stopEditor.SelectedActionKind = stopEditor.ActionKinds.First(k => k.Kind == PanelActionKind.StopScripts);
        Assert.IsTrue(stopEditor.IsStopScripts);
        Assert.IsInstanceOfType<StopScriptsAction>(stopButton.Action);
        Assert.AreEqual(PanelActionDescriber.DescribeKind(PanelActionKind.StopScripts), stopEditor.ActionSummary);
    }
}
