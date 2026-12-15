using System.Data;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace ToolsDA;

public partial class MainWindow : Window
{
    private const string PgSample = "Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=your_password";
    private const string OracleSample = "Data Source=localhost:1521/ORCLPDB1;User Id=system;Password=your_password;";
    private DataTable? _currentTable;
    private List<SavedQuery> _allSavedQueries = [];

    public MainWindow()
    {
        InitializeComponent();
        ConnStrBox.Text = PgSample;
        try
        {
            DbHelper.EnsureLocalDb();
            RefreshLists();
        }
        catch (Exception ex)
        {
            ShowError("Startup / Local DB Error", ex);
        }
    }

    private string SelectedDbType => (DbTypeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "PostgreSQL";

    private void DbTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConnStrBox == null) return;
        if (SelectedDbType == "Local SQLite")
        {
            ConnStrBox.Text = DbHelper.LocalConnStr;
            return;
        }
        if (string.IsNullOrWhiteSpace(ConnStrBox.Text)
            || ConnStrBox.Text == PgSample
            || ConnStrBox.Text == OracleSample
            || ConnStrBox.Text == DbHelper.LocalConnStr)
        {
            ConnStrBox.Text = SelectedDbType == "Oracle" ? OracleSample : PgSample;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && RunBtn.IsEnabled)
        {
            e.Handled = true;
            RunBtn_Click(sender, e);
        }
        else if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            NewQueryBtn_Click(sender, e);
        }
    }

    private void NewQueryBtn_Click(object sender, RoutedEventArgs e)
    {
        SavedQueriesList.SelectedItem = null;
        var existingNames = new HashSet<string>(_allSavedQueries.Select(q => q.Name), StringComparer.OrdinalIgnoreCase);
        int idx = 1;
        while (existingNames.Contains($"Query_{idx}"))
            idx++;

        QueryNameBox.Text = $"Query_{idx}";
        SqlBox.Clear();
        LocalTableBox.Clear();
        _currentTable = null;
        ResultGrid.ItemsSource = null;
        SqlBox.Focus();
        StatusText.Text = $"New query '{QueryNameBox.Text}' ready.";
    }

    private async void TestConnBtn_Click(object sender, RoutedEventArgs e)
    {
        var connStr = ConnStrBox.Text.Trim();
        if (string.IsNullOrEmpty(connStr))
        {
            MessageBox.Show("Please enter a connection string.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true, "Testing connection...");
        try
        {
            await DbHelper.TestConnectionAsync(SelectedDbType, connStr);
            StatusText.Text = $"Connected to {SelectedDbType} successfully.";
            MessageBox.Show("Connection successful!", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowError("Connection Error", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RunBtn_Click(object sender, RoutedEventArgs e)
    {
        var connStr = ConnStrBox.Text.Trim();
        if (string.IsNullOrEmpty(connStr))
        {
            MessageBox.Show("Please enter a connection string.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var sql = SqlBox.Text.Trim();
        if (string.IsNullOrEmpty(sql))
        {
            MessageBox.Show("Please enter a SQL query.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true, "Executing query...");
        var sw = Stopwatch.StartNew();
        try
        {
            _currentTable = await DbHelper.ExecuteQueryAsync(SelectedDbType, connStr, sql);
            ResultGrid.ItemsSource = _currentTable.DefaultView;
            sw.Stop();
            StatusText.Text = $"Rows: {_currentTable.Rows.Count} | Elapsed: {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception ex)
        {
            ShowError("Query Error", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SaveQueryBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = QueryNameBox.Text.Trim();
        var connStr = ConnStrBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(connStr) || string.IsNullOrWhiteSpace(SqlBox.Text))
        {
            MessageBox.Show("Query name, connection string, and SQL are required.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            DbHelper.SaveQuery(name, SelectedDbType, connStr, SqlBox.Text);
            RefreshLists();
            StatusText.Text = $"Saved query '{name}' for {SelectedDbType}.";
        }
        catch (Exception ex)
        {
            ShowError("Save Query Error", ex);
        }
    }

    private void SaveResultBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable == null)
        {
            MessageBox.Show("No query result to save.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rawName = string.IsNullOrWhiteSpace(LocalTableBox.Text)
            ? $"tbl_{DateTime.Now:HHmmss}"
            : LocalTableBox.Text.Trim();

        try
        {
            var savedTableName = DbHelper.SaveResultAsTable(rawName, SelectedDbType, SqlBox.Text, _currentTable);
            LocalTableBox.Text = savedTableName;
            RefreshLists();
            StatusText.Text = $"Saved {_currentTable.Rows.Count} rows into local table '{savedTableName}'.";
        }
        catch (Exception ex)
        {
            ShowError("Save Local Table Error", ex);
        }
    }

    private void ExportExcelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable == null)
        {
            MessageBox.Show("No query result to export.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog { Filter = "Excel Workbook (*.xlsx)|*.xlsx", FileName = $"{SafeFileName(QueryNameBox.Text)}.xlsx" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            DbHelper.ExportExcel(dlg.FileName, _currentTable);
            StatusText.Text = $"Exported Excel: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            ShowError("Export Error", ex);
        }
    }

    private void ExportJsonBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable == null)
        {
            MessageBox.Show("No query result to export.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog { Filter = "JSON File (*.json)|*.json", FileName = $"{SafeFileName(QueryNameBox.Text)}.json" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            DbHelper.ExportJson(dlg.FileName, _currentTable);
            StatusText.Text = $"Exported JSON: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            ShowError("Export Error", ex);
        }
    }

    private void SavedQueriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedQueriesList.SelectedItems.Count != 1 || SavedQueriesList.SelectedItem is not SavedQuery q) return;
        DbTypeCombo.SelectedIndex = q.DbType switch
        {
            "Oracle" => 1,
            "Local SQLite" => 2,
            _ => 0
        };
        QueryNameBox.Text = q.Name;
        ConnStrBox.Text = q.ConnectionString;
        SqlBox.Text = q.SqlText;
        StatusText.Text = $"Loaded query '{q.Name}' (updated {q.UpdatedAt}).";
    }

    private void SavedResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedResultsList.SelectedItem is not SavedResult r) return;
        try
        {
            _currentTable = DbHelper.LoadLocalTable(r.TableName);
            ResultGrid.ItemsSource = _currentTable.DefaultView;
            LocalTableBox.Text = r.TableName;
            StatusText.Text = $"Loaded local table '{r.TableName}' ({_currentTable.Rows.Count} rows).";
        }
        catch (Exception ex)
        {
            ShowError("Load Local Table Error", ex);
        }
    }

    private void QueryLocalTableBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SavedResultsList.SelectedItem is not SavedResult r)
        {
            MessageBox.Show("Select a local table first.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DbTypeCombo.SelectedIndex = 2;
        ConnStrBox.Text = DbHelper.LocalConnStr;
        SqlBox.Text = $"SELECT * FROM \"{r.TableName}\" LIMIT 100;";
        StatusText.Text = $"Ready to query local.db (table '{r.TableName}').";
    }

    private void QuerySearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyQueryFilter();

    private void ClearQuerySearchBtn_Click(object sender, RoutedEventArgs e)
    {
        QuerySearchBox.Clear();
        QuerySearchBox.Focus();
    }

    private void SavedQueriesList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            DeleteQueryBtn_Click(sender, e);
        }
    }

    private void DeleteQueryBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = SavedQueriesList.SelectedItems.OfType<SavedQuery>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select one or more queries to delete.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var prompt = selected.Count == 1
            ? $"Delete saved query '{selected[0].Name}'?"
            : $"Delete {selected.Count} selected queries?";
        if (MessageBox.Show(prompt, "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            DbHelper.DeleteQueries(selected.Select(q => q.Id).ToList());
            RefreshLists();
            StatusText.Text = selected.Count == 1
                ? $"Deleted query '{selected[0].Name}'."
                : $"Deleted {selected.Count} queries.";
        }
        catch (Exception ex)
        {
            ShowError("Delete Query Error", ex);
        }
    }

    private void DeleteResultBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SavedResultsList.SelectedItem is not SavedResult r) return;
        try
        {
            DbHelper.DeleteResult(r.Id, r.TableName);
            RefreshLists();
            StatusText.Text = $"Dropped local table '{r.TableName}'.";
        }
        catch (Exception ex)
        {
            ShowError("Delete Local Table Error", ex);
        }
    }

    private void RefreshLists()
    {
        try
        {
            _allSavedQueries = DbHelper.GetSavedQueries();
            ApplyQueryFilter();
            SavedResultsList.ItemsSource = DbHelper.GetSavedResults();
        }
        catch (Exception ex)
        {
            ShowError("Refresh Lists Error", ex);
        }
    }

    private void ShowError(string title, Exception ex)
    {
        var details = DbHelper.FormatError(ex);
        StatusText.Text = $"{title}: {ex.Message}";
        MessageBox.Show(details, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void ApplyQueryFilter()
    {
        var keyword = QuerySearchBox?.Text.Trim() ?? "";
        if (string.IsNullOrEmpty(keyword))
        {
            SavedQueriesList.ItemsSource = _allSavedQueries;
            return;
        }

        SavedQueriesList.ItemsSource = _allSavedQueries.Where(q =>
            q.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            q.DbType.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            q.ConnectionString.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            q.SqlText.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void SetBusy(bool busy, string? status = null)
    {
        RunBtn.IsEnabled = !busy;
        TestConnBtn.IsEnabled = !busy;
        if (status != null) StatusText.Text = status;
    }

    private static string SafeFileName(string name) =>
        string.IsNullOrWhiteSpace(name) ? "export" : string.Concat(name.Trim().Split(System.IO.Path.GetInvalidFileNameChars()));
}
