using System.IO;
using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Data;

namespace ClipForge.App.Screens.Settings;

/// <summary>SET-7; the context is the <see cref="DataFolder"/>.</summary>
internal partial class DataFolderBlock : UserControl
{
    public DataFolderBlock() => InitializeComponent();

    /// <summary>Opens this folder.</summary>
    public Action<string> Open { get; set; } = _ => { };

    private void OnFolder(object sender, RoutedEventArgs e) => Open(((DataFolder)DataContext).Root);

    // The log of today and those of the steps are files of this folder; without it Explorer would open some other one.
    private void OnLogs(object sender, RoutedEventArgs e) =>
        Open(((DataFolder)DataContext) is var data && Directory.Exists(data.Logs) ? data.Logs : data.Root);
}
