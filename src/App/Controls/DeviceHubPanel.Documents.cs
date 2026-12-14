using System.Text.Json;
using System.Windows.Controls;

namespace IPhoneMirror.App.Controls;

internal sealed partial class DeviceHubPanel
{
    private bool _loadingDocumentScopes;
    private string? SelectedDocumentBundle => Option(FileRoot).StartsWith("documents:", StringComparison.Ordinal)
        ? Option(FileRoot)[10..] : null;

    private void ResetDocumentScopes()
    {
        _loadingDocumentScopes = true;
        try
        {
            FileRoot.SelectedIndex = 0;
            while (FileRoot.Items.Count > 2) FileRoot.Items.RemoveAt(FileRoot.Items.Count - 1);
        }
        finally { _loadingDocumentScopes = false; }
    }

    private object? DocumentArguments(string action, object? arguments)
    {
        if (SelectedDocumentBundle is not { } bundle || action is not ("list_dir" or "read_file" or "upload_file" or "delete_file")) return arguments;
        var scoped = JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());
        scoped["root"] = JsonSerializer.SerializeToElement("documents");
        scoped["bundleId"] = JsonSerializer.SerializeToElement(bundle);
        return scoped;
    }

    private async Task RefreshFilesAsync(Operation op)
    {
        // An optional installation-proxy failure must not block media or
        // crash reports. Build the replacement list before touching the UI.
        string? notice = null;
        ComboBoxItem[]? choices = null;
        try
        {
            var result = await op.Call("shared_document_apps");
            choices = result.GetProperty("apps").EnumerateArray().Select(app =>
            {
                var name = app.GetProperty("name").GetString();
                var bundle = app.GetProperty("bundleId").GetString();
                if (string.IsNullOrWhiteSpace(bundle)) throw new JsonException("Missing document bundle.");
                return new ComboBoxItem
                {
                    Content = name + " · " + L("SharedDocuments"),
                    DataContext = name,
                    Tag = "documents:" + bundle,
                    ToolTip = bundle
                };
            }).ToArray();
        }
        catch (OperationCanceledException) when (op.Token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            op.Check();
            _viewModel.AddDiagnosticLog("Device management document discovery: " + error);
            notice = L("PanelDocumentsUnavailable");
        }
        op.Check();
        if (choices is not null && !ReplaceDocumentScopes(choices))
        {
            ResetFileDirectory();
            notice = L("PanelDocumentsRemoved");
        }
        await BrowseAsync(op, targetPath: _listedFilePath);
        if (notice is not null) StatusText.Text = notice;
    }

    private bool ReplaceDocumentScopes(ComboBoxItem[] choices)
    {
        var selected = Option(FileRoot);
        _loadingDocumentScopes = true;
        try
        {
            while (FileRoot.Items.Count > 2) FileRoot.Items.RemoveAt(FileRoot.Items.Count - 1);
            foreach (var choice in choices) FileRoot.Items.Add(choice);
            var previous = FileRoot.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selected));
            FileRoot.SelectedItem = previous ?? FileRoot.Items[0];
            return previous is not null;
        }
        finally { _loadingDocumentScopes = false; }
    }

}
