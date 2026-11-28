using System;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Easy2Do.Views;

public partial class TextAttachmentWindow : Window
{
    public string AttachmentText { get; private set; } = string.Empty;
    public bool IsSaved { get; private set; }
    public bool IsDeleted { get; private set; }

    private static readonly Regex NumberedPrefixRegex = new(@"^(\d+)\.\s", RegexOptions.Compiled);
    private static readonly Regex OldBulletRegex = new(@"^(\s*)• ", RegexOptions.Compiled | RegexOptions.Multiline);

    // Markdown bullet. Older attachments used "• ", which is still continued and rendered as a list.
    private const string BulletPrefix = "- ";
    private const string OldBulletPrefix = "• ";
    private const string TaskPrefix = "- [ ] ";

    public TextAttachmentWindow()
    {
        InitializeComponent();
        EditorTextBox.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        ShowMode(preview: false);
    }

    public TextAttachmentWindow(string existingText) : this()
    {
        AttachmentText = existingText;
        EditorTextBox.Text = existingText;
        // Open on the formatted view when there is something to read.
        ShowMode(preview: !string.IsNullOrWhiteSpace(existingText));
    }

    // ---- edit / preview ----

    private void OnEditClick(object? sender, RoutedEventArgs e) => ShowMode(preview: false);

    private void OnPreviewClick(object? sender, RoutedEventArgs e) => ShowMode(preview: true);

    private void ShowMode(bool preview)
    {
        if (preview)
        {
            var text = EditorTextBox.Text ?? string.Empty;
            PreviewViewer.Markdown = string.IsNullOrWhiteSpace(text) ? "*Nothing here yet.*" : PrepareMarkdown(text);
        }

        EditorTextBox.IsVisible = !preview;
        PreviewBorder.IsVisible = preview;
        FormatButtons.IsVisible = !preview;
        EditToggle.IsChecked = !preview;
        PreviewToggle.IsChecked = preview;
        if (!preview) EditorTextBox.Focus();
    }

    /// <summary>
    /// Makes the text render the way it was typed: "• " lines become bullets, and every
    /// line break is kept (like the web app's "breaks" option), except inside code fences.
    /// </summary>
    internal static string PrepareMarkdown(string text)
    {
        var lines = OldBulletRegex.Replace(text.Replace("\r\n", "\n"), "$1- ").Split('\n');
        var sb = new StringBuilder();
        var inFence = false;
        foreach (var line in lines)
        {
            var isFence = line.TrimStart().StartsWith("```");
            if (isFence) inFence = !inFence;
            sb.Append(line);
            if (!inFence && !isFence && line.Trim().Length > 0 && !line.EndsWith("  "))
                sb.Append("  ");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ---- formatting buttons ----

    private void OnBoldClick(object? sender, RoutedEventArgs e)
    {
        var text = EditorTextBox.Text ?? string.Empty;
        var start = Math.Clamp(Math.Min(EditorTextBox.SelectionStart, EditorTextBox.SelectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(EditorTextBox.SelectionStart, EditorTextBox.SelectionEnd), 0, text.Length);
        EditorTextBox.Text = text.Insert(end, "**").Insert(start, "**");
        EditorTextBox.SelectionStart = start + 2;
        EditorTextBox.SelectionEnd = end + 2;
        EditorTextBox.Focus();
    }

    private void OnHeadingClick(object? sender, RoutedEventArgs e)
    {
        var text = EditorTextBox.Text ?? string.Empty;
        var caretIndex = Math.Clamp(EditorTextBox.CaretIndex, 0, text.Length);
        var lineStart = caretIndex > 0 ? text.LastIndexOf('\n', caretIndex - 1) + 1 : 0;
        EditorTextBox.Text = text.Insert(lineStart, "# ");
        EditorTextBox.CaretIndex = caretIndex + 2;
        EditorTextBox.Focus();
    }

    private void OnBulletClick(object? sender, RoutedEventArgs e)
    {
        InsertListPrefix(BulletPrefix);
    }

    private void OnNumberedClick(object? sender, RoutedEventArgs e)
    {
        InsertListPrefix("1. ");
    }

    private void OnTaskClick(object? sender, RoutedEventArgs e)
    {
        InsertListPrefix(TaskPrefix);
    }

    private void InsertListPrefix(string prefix)
    {
        var text = EditorTextBox.Text ?? string.Empty;
        var caretIndex = Math.Clamp(EditorTextBox.CaretIndex, 0, text.Length);

        var lineStart = caretIndex > 0 ? text.LastIndexOf('\n', caretIndex - 1) + 1 : 0;

        if (caretIndex == lineStart || string.IsNullOrWhiteSpace(text[lineStart..caretIndex]))
        {
            EditorTextBox.Text = text.Insert(lineStart, prefix);
            EditorTextBox.CaretIndex = lineStart + prefix.Length;
        }
        else
        {
            var insertion = "\n" + prefix;
            EditorTextBox.Text = text.Insert(caretIndex, insertion);
            EditorTextBox.CaretIndex = caretIndex + insertion.Length;
        }

        EditorTextBox.Focus();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        var text = EditorTextBox.Text ?? string.Empty;
        var caretIndex = Math.Clamp(EditorTextBox.CaretIndex, 0, text.Length);

        var lineStart = caretIndex > 0 ? text.LastIndexOf('\n', caretIndex - 1) + 1 : 0;
        var lineText = text[lineStart..caretIndex];

        // Tasks first ("- [ ] " also starts with "- "), then markdown and older bullets.
        string? prefix =
            lineText.StartsWith(TaskPrefix) || lineText.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase) ? TaskPrefix
            : lineText.StartsWith(BulletPrefix) ? BulletPrefix
            : lineText.StartsWith(OldBulletPrefix) ? OldBulletPrefix
            : null;

        if (prefix != null)
        {
            var content = lineText[prefix.Length..];
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(content))
            {
                // Empty list line — remove it and stop the list
                EditorTextBox.Text = text[..lineStart] + text[caretIndex..];
                EditorTextBox.CaretIndex = lineStart;
            }
            else
            {
                // Continue the list
                var insertion = "\n" + prefix;
                EditorTextBox.Text = text.Insert(caretIndex, insertion);
                EditorTextBox.CaretIndex = caretIndex + insertion.Length;
            }
            return;
        }

        // Check for numbered prefix
        var match = NumberedPrefixRegex.Match(lineText);
        if (match.Success)
        {
            var content = lineText[match.Length..];
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(content))
            {
                // Empty numbered line — remove it and stop the list
                EditorTextBox.Text = text[..lineStart] + text[caretIndex..];
                EditorTextBox.CaretIndex = lineStart;
            }
            else
            {
                // Continue with next number
                var nextNumber = int.Parse(match.Groups[1].Value) + 1;
                var insertion = "\n" + nextNumber + ". ";
                EditorTextBox.Text = text.Insert(caretIndex, insertion);
                EditorTextBox.CaretIndex = caretIndex + insertion.Length;
            }
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        AttachmentText = EditorTextBox.Text ?? string.Empty;
        IsSaved = true;
        Close();
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        AttachmentText = string.Empty;
        IsDeleted = true;
        IsSaved = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        IsSaved = false;
        Close();
    }
}
