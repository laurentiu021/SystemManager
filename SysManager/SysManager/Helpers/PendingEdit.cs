// SysManager · PendingEdit
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Windows;
using System.Windows.Controls;

namespace SysManager.Helpers;

/// <summary>
/// Commits what is being typed in the box that has the keyboard focus, so a key that runs the tab's command runs it
/// with what the box shows.
/// </summary>
/// <remarks>
/// A box hands its text to the view model when it loses focus, WPF's default, and F5 runs the open tab's command from
/// the window's KeyDown, which moves no focus. So typing 50 over 500 in Large Files' Min size and pressing F5 scanned
/// with 500, and Disk Analyzer and Duplicate Finder scanned the previous folder under a box naming the new one (#3272).
/// An editable ComboBox, as those two use, types into a TextBox of its own template, and its own Text is what is bound.
/// </remarks>
internal static class PendingEdit
{
    /// <summary>Commits the edit in <paramref name="focused"/>, when it is a box with one.</summary>
    public static void Commit(IInputElement? focused)
    {
        switch (focused)
        {
            case TextBox { TemplatedParent: ComboBox { IsEditable: true } combo }:
                combo.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                break;
            case TextBox box:
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                break;
        }
    }
}
