// SysManager · PendingEditTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Windows.Controls;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>
/// F5 ran the tab's command with the value a box had before it was edited: a box commits when it loses focus, and the
/// key moves no focus (#3272).
/// </summary>
public partial class PendingEditTests
{
    private sealed partial class Source : ObservableObject
    {
        [ObservableProperty] private string _value = "500";
    }

    private static TextBox BoxOver(Source source)
    {
        var box = new TextBox();
        box.SetBinding(TextBox.TextProperty, new Binding(nameof(Source.Value)) { Source = source, Mode = BindingMode.TwoWay });
        return box;
    }

    [StaFact]
    public void ATextBoxBeingEdited_IsCommitted()
    {
        var source = new Source();
        var box = BoxOver(source);
        box.Text = "50";
        Assert.Equal("500", source.Value);   // precondition: it commits only when it loses focus

        PendingEdit.Commit(box);

        Assert.Equal("50", source.Value);
    }

    [StaFact]
    public void AnEditableComboBoxBeingEdited_IsCommitted()
    {
        var source = new Source { Value = @"C:\Photos" };
        var combo = new ComboBox { IsEditable = true };
        combo.SetBinding(ComboBox.TextProperty, new Binding(nameof(Source.Value))
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
        });
        // The smallest template an editable ComboBox types into, so the test needs no theme: a TextBox of that name.
        combo.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate TargetType='ComboBox' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><TextBox x:Name='PART_EditableTextBox'/></ControlTemplate>");
        Assert.True(combo.ApplyTemplate(), "the ComboBox did not build its template");
        var typed = Assert.IsType<TextBox>(combo.Template.FindName("PART_EditableTextBox", combo));
        combo.Text = @"D:\Music";
        Assert.Equal(@"C:\Photos", source.Value);   // precondition

        PendingEdit.Commit(typed);

        Assert.Equal(@"D:\Music", source.Value);
    }

    [StaFact]
    public void SomethingThatIsNotABox_IsLeftAlone()
        => PendingEdit.Commit(new Button());
}
