using System.Reflection;
using System.Windows;
using LocalClip.App.Views;
using LocalClip.App.Views.Components;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>
/// Task 10 moved the editor into <see cref="EditorView"/>, the library into
/// <see cref="ShelfView"/> and the capture status into <see cref="StatusPill"/>; each
/// has its own XAML name scope. These helpers reach their named parts and members the
/// same reflective way the fixtures reach MainWindow's.
/// </summary>
internal static class ShellParts
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static EditorView Editor(MainWindow window) =>
        Assert.IsType<EditorView>(typeof(MainWindow).GetProperty("Editor", Hidden)!.GetValue(window));
    public static ShelfView Shelf(MainWindow window) =>
        Assert.IsType<ShelfView>(typeof(MainWindow).GetProperty("Shelf", Hidden)!.GetValue(window));
    public static StatusPill Pill(MainWindow window) =>
        Assert.IsType<StatusPill>(typeof(MainWindow).GetProperty("Pill", Hidden)!.GetValue(window));

    public static T EditorPart<T>(MainWindow window, string name) => Assert.IsAssignableFrom<T>(Editor(window).FindName(name));
    public static T ShelfPart<T>(MainWindow window, string name) => Assert.IsAssignableFrom<T>(Shelf(window).FindName(name));
    public static T PillPart<T>(MainWindow window, string name) => Assert.IsAssignableFrom<T>(Pill(window).FindName(name));

    public static FieldInfo EditorField(string name) => typeof(EditorView).GetField(name, Hidden)!;
    public static object? CallEditor(MainWindow window, string name, params object?[] args) =>
        typeof(EditorView).GetMethod(name, Hidden)!.Invoke(Editor(window), args);
    public static object? CallShelf(MainWindow window, string name, params object?[] args) =>
        typeof(ShelfView).GetMethod(name, Hidden)!.Invoke(Shelf(window), args);

    /// <summary>A value of the shell's internal ShellContent enum ("Shelf", "Editor", "Settings").</summary>
    public static object Content(string name) =>
        Enum.Parse(typeof(MainWindow).Assembly.GetType("LocalClip.App.ShellContent")!, name);

    /// <summary>Marks which view the shell routes keys to, without the show/hide side effects.</summary>
    public static void SetRoutedContent(MainWindow window, string name) =>
        typeof(MainWindow).GetField("_content", Hidden)!.SetValue(window, Content(name));
}
