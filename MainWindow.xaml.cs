using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace ToolsDA;

public partial class MainWindow : Window
{
    private const string PgSample = "Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=your_password";
    private const string OracleSample = "Data Source=localhost:1521/ORCLPDB1;User Id=system;Password=your_password;";
    private const string AllColumnsOption = "Tất cả cột";
    private DataTable? _currentTable;
    private DataTable? _displayedTable;
    private long? _lastElapsedMs;
    private bool _isUpdatingResultFilter;
    private readonly List<string> _groupColumns = [];
    private Point _dragStartPoint;
    private string? _dragColumnName;
    private List<SavedQuery> _allSavedQueries = [];
    private List<DbTableSchema> _loadedSchemas = [];
    private bool _suppressSqlSuggest;
    private int _suggestReplaceStart;
    private int _suggestReplaceLength;

    private static readonly string[] SqlKeywords =
    [
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "EXISTS", "BETWEEN", "LIKE",
        "JOIN", "LEFT JOIN", "RIGHT JOIN", "INNER JOIN", "ON", "GROUP BY", "ORDER BY",
        "HAVING", "DISTINCT", "AS", "CASE", "WHEN", "THEN", "ELSE", "END",
        "INSERT INTO", "VALUES", "UPDATE", "SET", "DELETE FROM", "TRUNCATE TABLE",
        "COUNT(*)", "SUM(", "AVG(", "MIN(", "MAX(", "COALESCE(", "NVL(",
        "FETCH FIRST 100 ROWS ONLY", "LIMIT 100", "BEGIN\n    \nEND;"
    ];

    public MainWindow()
    {
        InitializeComponent();
        ConnStrBox.Text = PgSample;
        try
        {
            DbHelper.EnsureLocalDb();
            RefreshLists();
            LoadCachedSchemaForCurrentConnection();
        }
        catch (Exception ex)
        {
            ShowError("Startup / Local DB Error", ex);
        }
    }

    private string SelectedDbType =>
        DbOracleRadio?.IsChecked == true ? "Oracle" :
        DbLocalRadio?.IsChecked == true ? "Local SQLite" :
        "PostgreSQL";

    private void SetSelectedDbType(string dbType)
    {
        if (dbType == "Oracle")
            DbOracleRadio.IsChecked = true;
        else if (dbType == "Local SQLite")
            DbLocalRadio.IsChecked = true;
        else
            DbPostgresRadio.IsChecked = true;
    }

    private void DbTypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ConnStrBox == null) return;
        if (SelectedDbType == "Local SQLite")
        {
            ConnStrBox.Text = DbHelper.LocalConnStr;
            LoadCachedSchemaForCurrentConnection();
            return;
        }
        if (string.IsNullOrWhiteSpace(ConnStrBox.Text)
            || ConnStrBox.Text == PgSample
            || ConnStrBox.Text == OracleSample
            || ConnStrBox.Text == DbHelper.LocalConnStr)
        {
            ConnStrBox.Text = SelectedDbType == "Oracle" ? OracleSample : PgSample;
        }
        LoadCachedSchemaForCurrentConnection();
    }

    private void SavedConnCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedConnCombo.SelectedItem is not SavedConnection c) return;
        SetSelectedDbType(c.DbType);
        ConnNameBox.Text = c.Name;
        ConnStrBox.Text = c.ConnectionString;
        LoadCachedSchemaForCurrentConnection();
        StatusText.Text = $"Loaded connection '{c.Name}' ({c.DbType}).";
    }

    private void SaveConnBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = ConnNameBox.Text.Trim();
        var connStr = ConnStrBox.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(connStr))
        {
            MessageBox.Show("Vui lòng nhập tên connection và connection string.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            DbHelper.SaveConnection(name, SelectedDbType, connStr);
            RefreshLists();
            if (SavedConnCombo.ItemsSource is IEnumerable<SavedConnection> conns)
                SavedConnCombo.SelectedItem = conns.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            StatusText.Text = $"Saved connection '{name}' ({SelectedDbType}).";
        }
        catch (Exception ex)
        {
            ShowError("Save Connection Error", ex);
        }
    }

    private void DeleteConnBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SavedConnCombo.SelectedItem is not SavedConnection c)
        {
            MessageBox.Show("Chọn một connection đã lưu để xóa.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show($"Xóa connection '{c.Name}'?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            DbHelper.DeleteConnection(c.Id);
            ConnNameBox.Clear();
            RefreshLists();
            StatusText.Text = $"Deleted connection '{c.Name}'.";
        }
        catch (Exception ex)
        {
            ShowError("Delete Connection Error", ex);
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
        DisplayResultTable(null);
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

        var allowMulti = MultiStatementToggle.IsChecked == true;
        SetBusy(true, allowMulti ? "Executing multi-statement SQL..." : "Executing query...");
        var sw = Stopwatch.StartNew();
        try
        {
            var table = await DbHelper.ExecuteQueryAsync(SelectedDbType, connStr, sql, allowMulti);
            sw.Stop();
            DisplayResultTable(table, sw.ElapsedMilliseconds);
            StatusText.Text = $"Rows: {table.Rows.Count:N0} | Elapsed: {sw.ElapsedMilliseconds} ms";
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
            var connTag = ResolveConnectionTag(SelectedDbType, connStr);
            DbHelper.SaveQuery(name, SelectedDbType, connStr, SqlBox.Text, connTag);
            RefreshLists();
            StatusText.Text = string.IsNullOrEmpty(connTag)
                ? $"Saved query '{name}' for {SelectedDbType}."
                : $"Saved query '{name}' [Tag: {connTag}].";
        }
        catch (Exception ex)
        {
            ShowError("Save Query Error", ex);
        }
    }

    private string ResolveConnectionTag(string dbType, string connStr)
    {
        var typed = ConnNameBox.Text.Trim();
        if (!string.IsNullOrEmpty(typed))
            return typed;

        if (SavedConnCombo.ItemsSource is IEnumerable<SavedConnection> conns)
        {
            var match = conns.FirstOrDefault(c =>
                string.Equals(c.DbType, dbType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.ConnectionString, connStr, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return match.Name;
        }

        return "";
    }

    private void NewLocalTableBtn_Click(object sender, RoutedEventArgs e)
    {
        SavedResultsList.SelectedItem = null;
        var existing = (SavedResultsList.ItemsSource as IEnumerable<SavedResult>)?
            .Select(r => r.TableName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        int idx = 1;
        while (existing.Contains($"local_data_{idx}"))
            idx++;

        var newName = $"local_data_{idx}";
        LocalTableBox.Text = newName;
        LocalTableBox.Focus();
        LocalTableBox.SelectAll();
        StatusText.Text = $"New local table '{newName}' ready.";
    }

    private async void ImportExcelBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Excel & CSV Files (*.xlsx;*.csv)|*.xlsx;*.csv|All Files (*.*)|*.*",
            Title = "Chọn file Excel để import vào Local DB"
        };
        if (dlg.ShowDialog() != true) return;

        var rawName = string.IsNullOrWhiteSpace(LocalTableBox.Text) || LocalTableBox.Text.Trim() == "local_data_1"
            ? System.IO.Path.GetFileNameWithoutExtension(dlg.FileName)
            : LocalTableBox.Text.Trim();

        SetBusy(true, "Importing Excel to Local DB...");
        try
        {
            var fileName = dlg.FileName;
            var (table, savedTableName) = await Task.Run(() =>
            {
                var dt = DbHelper.LoadExcelAsDataTable(fileName);
                var tblName = DbHelper.SaveResultAsTable(
                    rawName,
                    "Excel Import",
                    $"-- Imported from: {System.IO.Path.GetFileName(fileName)}",
                    dt);
                return (dt, tblName);
            });

            LocalTableBox.Text = savedTableName;
            DisplayResultTable(table);
            RefreshLists();
            StatusText.Text = $"Imported {table.Rows.Count:N0} rows into local.db table '{savedTableName}'.";
            MessageBox.Show(
                $"Đã import {table.Rows.Count:N0} dòng vào bảng '{savedTableName}' (local.db).",
                "ToolsDA",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowError("Import Excel Error", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SaveResultBtn_Click(object sender, RoutedEventArgs e)
    {
        var exportTable = _displayedTable ?? _currentTable;
        if (exportTable == null)
        {
            MessageBox.Show("No query result to save.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rawName = string.IsNullOrWhiteSpace(LocalTableBox.Text)
            ? $"tbl_{DateTime.Now:HHmmss}"
            : LocalTableBox.Text.Trim();

        try
        {
            var savedTableName = DbHelper.SaveResultAsTable(rawName, SelectedDbType, SqlBox.Text, exportTable);
            LocalTableBox.Text = savedTableName;
            RefreshLists();
            StatusText.Text = $"Saved {exportTable.Rows.Count:N0} rows into local table '{savedTableName}'.";
        }
        catch (Exception ex)
        {
            ShowError("Save Local Table Error", ex);
        }
    }

    private void ExportExcelBtn_Click(object sender, RoutedEventArgs e)
    {
        var exportTable = _displayedTable ?? _currentTable;
        if (exportTable == null)
        {
            MessageBox.Show("No query result to export.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog { Filter = "Excel Workbook (*.xlsx)|*.xlsx", FileName = $"{SafeFileName(QueryNameBox.Text)}.xlsx" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            DbHelper.ExportExcel(dlg.FileName, exportTable);
            StatusText.Text = $"Exported Excel: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            ShowError("Export Error", ex);
        }
    }

    private void ExportJsonBtn_Click(object sender, RoutedEventArgs e)
    {
        var exportTable = _displayedTable ?? _currentTable;
        if (exportTable == null)
        {
            MessageBox.Show("No query result to export.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog { Filter = "JSON File (*.json)|*.json", FileName = $"{SafeFileName(QueryNameBox.Text)}.json" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            DbHelper.ExportJson(dlg.FileName, exportTable);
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
        SetSelectedDbType(q.DbType);
        QueryNameBox.Text = q.Name;
        ConnStrBox.Text = q.ConnectionString;
        SqlBox.Text = q.SqlText;
        DisplayResultTable(null);

        var tag = q.ConnectionName;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            ConnNameBox.Text = tag;
            if (SavedConnCombo.ItemsSource is IEnumerable<SavedConnection> conns)
                SavedConnCombo.SelectedItem = conns.FirstOrDefault(c => string.Equals(c.Name, tag, StringComparison.OrdinalIgnoreCase));
        }

        LoadCachedSchemaForCurrentConnection();
        StatusText.Text = $"Loaded query '{q.Name}' [{q.ConnectionTag}] (updated {q.UpdatedAt}).";
    }

    private void SavedResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedResultsList.SelectedItem is not SavedResult r) return;
        try
        {
            var table = DbHelper.LoadLocalTable(r.TableName);
            DisplayResultTable(table);
            LocalTableBox.Text = r.TableName;
            StatusText.Text = $"Loaded local table '{r.TableName}' ({table.Rows.Count:N0} rows).";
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

        SetSelectedDbType("Local SQLite");
        ConnStrBox.Text = DbHelper.LocalConnStr;
        SqlBox.Text = $"SELECT * FROM \"{r.TableName}\" LIMIT 100;";
        LoadCachedSchemaForCurrentConnection();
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
            SavedConnCombo.ItemsSource = DbHelper.GetSavedConnections();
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
        var filtered = string.IsNullOrEmpty(keyword)
            ? _allSavedQueries
            : _allSavedQueries.Where(q =>
                q.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                q.DbType.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                q.ConnectionTag.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                q.ConnectionString.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                q.SqlText.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        var view = CollectionViewSource.GetDefaultView(filtered);
        view.GroupDescriptions.Clear();
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SavedQuery.ConnectionTag)));
        SavedQueriesList.ItemsSource = view;
    }

    private void DisplayResultTable(DataTable? table, long? elapsedMs = null)
    {
        _currentTable = table;
        _lastElapsedMs = elapsedMs;
        _groupColumns.Clear();
        UpdateGroupBarUi();

        _isUpdatingResultFilter = true;
        ResultColumnFilterCombo.Items.Clear();
        ResultColumnFilterCombo.Items.Add(AllColumnsOption);
        if (table != null)
        {
            foreach (DataColumn col in table.Columns)
                ResultColumnFilterCombo.Items.Add(col.ColumnName);
        }
        ResultColumnFilterCombo.SelectedIndex = 0;
        ResultSearchBox.Clear();
        _isUpdatingResultFilter = false;

        ApplyResultFilter();
    }

    private void ResultFilter_Changed(object sender, EventArgs e)
    {
        if (_isUpdatingResultFilter) return;
        ApplyResultFilter();
    }

    private void ClearResultFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        _isUpdatingResultFilter = true;
        if (ResultColumnFilterCombo.Items.Count > 0)
            ResultColumnFilterCombo.SelectedIndex = 0;
        ResultSearchBox.Clear();
        _isUpdatingResultFilter = false;

        ApplyResultFilter();
        ResultSearchBox.Focus();
    }

    private void FilterBySelectedCell_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTable == null || ResultGrid.CurrentCell.Column == null || ResultGrid.CurrentCell.Item is not DataRowView drv)
            return;

        var colName = ResultGrid.CurrentCell.Column.SortMemberPath;
        if (string.IsNullOrEmpty(colName) || !_currentTable.Columns.Contains(colName))
            colName = ResultGrid.CurrentCell.Column.Header?.ToString() ?? "";

        if (!_currentTable.Columns.Contains(colName)) return;

        var cellText = drv[colName]?.ToString() ?? "";

        _isUpdatingResultFilter = true;
        ResultColumnFilterCombo.SelectedItem = colName;
        ResultSearchBox.Text = cellText;
        _isUpdatingResultFilter = false;

        ApplyResultFilter();
    }

    private void ApplyResultFilter()
    {
        if (_currentTable == null)
        {
            _displayedTable = null;
            ResultGrid.ItemsSource = null;
            ResultGrid.Columns.Clear();
            ResultSummaryText.Text = "Kết quả thực thi: 0 dòng";
            CountSummaryText.Text = "COUNT: 0 dòng";
            NumericSummaryItems.ItemsSource = null;
            NumericSummaryBar.Visibility = Visibility.Collapsed;
            return;
        }

        var rawKeyword = ResultSearchBox.Text.Trim();
        var normalizedKeyword = RemoveDiacritics(rawKeyword);
        var selectedCol = ResultColumnFilterCombo.SelectedItem as string;
        var hasFilter = !string.IsNullOrEmpty(normalizedKeyword);

        DataTable filteredBase;
        if (!hasFilter)
        {
            filteredBase = _currentTable;
        }
        else
        {
            var filtered = _currentTable.Clone();
            DataColumn[] targetCols = !string.IsNullOrEmpty(selectedCol)
                && selectedCol != AllColumnsOption
                && _currentTable.Columns.Contains(selectedCol)
                ? [_currentTable.Columns[selectedCol]!]
                : [.. _currentTable.Columns.Cast<DataColumn>()];

            foreach (DataRow row in _currentTable.Rows)
            {
                var matched = false;
                foreach (var col in targetCols)
                {
                    var text = row[col]?.ToString();
                    if (string.IsNullOrEmpty(text)) continue;

                    if (RemoveDiacritics(text).Contains(normalizedKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }

                if (matched)
                    filtered.ImportRow(row);
            }

            filteredBase = filtered;
        }

        var activeGroupCols = _groupColumns.Where(c => filteredBase.Columns.Contains(c)).ToList();
        if (activeGroupCols.Count != _groupColumns.Count)
        {
            _groupColumns.Clear();
            _groupColumns.AddRange(activeGroupCols);
            UpdateGroupBarUi();
        }

        if (activeGroupCols.Count > 0)
        {
            _displayedTable = BuildGroupedTable(filteredBase, activeGroupCols);
            ResultSummaryText.Text = $"Kết quả thực thi: {_displayedTable.Rows.Count:N0} nhóm (từ {filteredBase.Rows.Count:N0} dòng)";
        }
        else
        {
            _displayedTable = filteredBase;
            if (hasFilter)
            {
                ResultSummaryText.Text = $"Kết quả thực thi: {_displayedTable.Rows.Count:N0} / {_currentTable.Rows.Count:N0} dòng";
            }
            else
            {
                ResultSummaryText.Text = _lastElapsedMs.HasValue
                    ? $"Kết quả thực thi: {_currentTable.Rows.Count:N0} dòng ({_lastElapsedMs.Value:N0} ms)"
                    : $"Kết quả thực thi: {_currentTable.Rows.Count:N0} dòng";
            }
        }

        ResultGrid.ItemsSource = _displayedTable.DefaultView;

        CountSummaryText.Text = $"COUNT: {_displayedTable.Rows.Count:N0} dòng";
        var summaries = ComputeNumericSummaries(_displayedTable);
        NumericSummaryItems.ItemsSource = summaries;
        NumericSumLabel.Visibility = summaries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NumericSummaryBar.Visibility = Visibility.Visible;
    }

    private void ResultGrid_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        e.Row.Header = (e.Row.GetIndex() + 1).ToString("N0");
    }

    private void ResultGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            for (int i = 0; i < ResultGrid.Items.Count; i++)
            {
                if (ResultGrid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row)
                    row.Header = (i + 1).ToString("N0");
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ResultGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dep) return;
        if (FindAncestor<Thumb>(dep) != null)
        {
            _dragColumnName = null;
            return;
        }

        var header = FindAncestor<DataGridColumnHeader>(dep);
        if (header?.Column == null || _currentTable == null)
        {
            _dragColumnName = null;
            return;
        }

        var colName = GetColumnName(header.Column);
        if (!string.IsNullOrEmpty(colName) && _currentTable.Columns.Contains(colName))
        {
            _dragStartPoint = e.GetPosition(null);
            _dragColumnName = colName;
        }
        else
        {
            _dragColumnName = null;
        }
    }

    private void ResultGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_dragColumnName))
            return;

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var colName = _dragColumnName;
        _dragColumnName = null;
        DragDrop.DoDragDrop(ResultGrid, new DataObject("GroupColumn", colName), DragDropEffects.Move);
    }

    private void GroupDropBar_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent("GroupColumn"))
        {
            e.Effects = DragDropEffects.Move;
            GroupDropBar.BorderBrush = (Brush)FindResource("ActionPrimaryBrush");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void GroupDropBar_DragLeave(object sender, DragEventArgs e)
    {
        GroupDropBar.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
    }

    private void GroupDropBar_Drop(object sender, DragEventArgs e)
    {
        GroupDropBar.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
        if (!e.Data.GetDataPresent("GroupColumn")) return;
        if (e.Data.GetData("GroupColumn") is not string colName) return;

        AddGroupColumn(colName);
        e.Handled = true;
    }

    private void GroupBySelectedColumn_Click(object sender, RoutedEventArgs e)
    {
        if (ResultGrid.CurrentCell.Column == null) return;
        var colName = GetColumnName(ResultGrid.CurrentCell.Column);
        if (!string.IsNullOrEmpty(colName))
            AddGroupColumn(colName);
    }

    private void RemoveGroupColumnBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string colName } && _groupColumns.Remove(colName))
        {
            UpdateGroupBarUi();
            ApplyResultFilter();
        }
    }

    private void ClearGroupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_groupColumns.Count == 0) return;
        _groupColumns.Clear();
        UpdateGroupBarUi();
        ApplyResultFilter();
    }

    private void AddGroupColumn(string colName)
    {
        if (_currentTable == null || !_currentTable.Columns.Contains(colName)) return;
        if (_groupColumns.Contains(colName, StringComparer.Ordinal)) return;

        _groupColumns.Add(colName);
        UpdateGroupBarUi();
        ApplyResultFilter();
    }

    private void UpdateGroupBarUi()
    {
        GroupColumnsItems.ItemsSource = null;
        GroupColumnsItems.ItemsSource = _groupColumns;
        var hasGroups = _groupColumns.Count > 0;
        GroupDropHint.Visibility = hasGroups ? Visibility.Collapsed : Visibility.Visible;
        ClearGroupBtn.Visibility = hasGroups ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string GetColumnName(DataGridColumn column)
    {
        var name = column.SortMemberPath;
        if (string.IsNullOrEmpty(name))
            name = column.Header?.ToString() ?? "";
        return name;
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void ResultGrid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (e.Column is not DataGridTextColumn textCol) return;
        var t = Nullable.GetUnderlyingType(e.PropertyType) ?? e.PropertyType;
        var isDecimalOrFloat = t == typeof(decimal) || t == typeof(double) || t == typeof(float);
        var isGroupCount = _groupColumns.Count > 0 && (e.PropertyName == "SO_DONG" || e.PropertyName.EndsWith("_COUNT", StringComparison.Ordinal));
        if (!isDecimalOrFloat && !isGroupCount) return;

        if (textCol.Binding is Binding binding)
            binding.StringFormat = "#,##0.####";

        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        textCol.ElementStyle = style;
    }

    private static DataTable BuildGroupedTable(DataTable source, IReadOnlyList<string> groupCols)
    {
        var groupSet = new HashSet<string>(groupCols, StringComparer.Ordinal);
        var numericCols = source.Columns.Cast<DataColumn>()
            .Where(c => !groupSet.Contains(c.ColumnName) && IsNumericType(c.DataType))
            .ToList();

        var accumulators = new List<GroupAccumulator>();
        var indexByKey = new Dictionary<string, GroupAccumulator>(StringComparer.Ordinal);
        var anyOverflow = new bool[numericCols.Count];

        foreach (DataRow row in source.Rows)
        {
            var keyBuilder = new StringBuilder();
            for (int i = 0; i < groupCols.Count; i++)
            {
                if (i > 0) keyBuilder.Append('\u001F');
                var v = row[groupCols[i]];
                keyBuilder.Append(v == null || v == DBNull.Value ? "\u0000" : v.ToString());
            }

            var key = keyBuilder.ToString();
            if (!indexByKey.TryGetValue(key, out var acc))
            {
                var gVals = new object[groupCols.Count];
                for (int i = 0; i < groupCols.Count; i++)
                    gVals[i] = row[groupCols[i]];

                acc = new GroupAccumulator(gVals, numericCols.Count);
                indexByKey[key] = acc;
                accumulators.Add(acc);
            }

            acc.RowCount++;

            for (int i = 0; i < numericCols.Count; i++)
            {
                var val = row[numericCols[i]];
                if (val == null || val == DBNull.Value) continue;

                acc.Counts[i]++;
                if (!acc.UseDouble[i])
                {
                    try
                    {
                        acc.DecSums[i] += Convert.ToDecimal(val, CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is OverflowException or InvalidCastException)
                    {
                        acc.UseDouble[i] = true;
                        anyOverflow[i] = true;
                        acc.DblSums[i] = (double)acc.DecSums[i] + Convert.ToDouble(val, CultureInfo.InvariantCulture);
                    }
                }
                else
                {
                    acc.DblSums[i] += Convert.ToDouble(val, CultureInfo.InvariantCulture);
                }
            }
        }

        var grouped = new DataTable();
        foreach (var gCol in groupCols)
            grouped.Columns.Add(gCol, source.Columns[gCol]!.DataType);

        grouped.Columns.Add("SO_DONG", typeof(int));

        var usedNames = new HashSet<string>(grouped.Columns.Cast<DataColumn>().Select(c => c.ColumnName), StringComparer.OrdinalIgnoreCase);
        var sumColNames = new string[numericCols.Count];
        var countColNames = new string[numericCols.Count];
        for (int i = 0; i < numericCols.Count; i++)
        {
            var baseName = numericCols[i].ColumnName;
            sumColNames[i] = MakeUniqueColName($"{baseName}_SUM", usedNames);
            grouped.Columns.Add(sumColNames[i], anyOverflow[i] ? typeof(double) : typeof(decimal));

            countColNames[i] = MakeUniqueColName($"{baseName}_COUNT", usedNames);
            grouped.Columns.Add(countColNames[i], typeof(int));
        }

        grouped.BeginLoadData();
        try
        {
            foreach (var acc in accumulators)
            {
                var outRow = grouped.NewRow();
                for (int i = 0; i < groupCols.Count; i++)
                    outRow[i] = acc.GroupValues[i];

                outRow["SO_DONG"] = acc.RowCount;

                for (int i = 0; i < numericCols.Count; i++)
                {
                    outRow[sumColNames[i]] = anyOverflow[i]
                        ? (acc.UseDouble[i] ? acc.DblSums[i] : (double)acc.DecSums[i])
                        : acc.DecSums[i];
                    outRow[countColNames[i]] = acc.Counts[i];
                }

                grouped.Rows.Add(outRow);
            }
        }
        finally
        {
            grouped.EndLoadData();
        }

        return grouped;
    }

    private static string MakeUniqueColName(string candidate, HashSet<string> usedNames)
    {
        var name = candidate;
        var suffix = 2;
        while (!usedNames.Add(name))
            name = $"{candidate}_{suffix++}";
        return name;
    }

    private sealed class GroupAccumulator(object[] groupValues, int numericCount)
    {
        public object[] GroupValues { get; } = groupValues;
        public int RowCount { get; set; }
        public decimal[] DecSums { get; } = new decimal[numericCount];
        public double[] DblSums { get; } = new double[numericCount];
        public bool[] UseDouble { get; } = new bool[numericCount];
        public int[] Counts { get; } = new int[numericCount];
    }

    private static string RemoveDiacritics(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            sb.Append(ch switch
            {
                'đ' => 'd',
                'Đ' => 'D',
                _ => ch
            });
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static List<NumericColumnSummary> ComputeNumericSummaries(DataTable table)
    {
        var result = new List<NumericColumnSummary>();
        if (table.Rows.Count == 0) return result;

        foreach (DataColumn col in table.Columns)
        {
            if (!IsNumericType(col.DataType)) continue;

            decimal decSum = 0m;
            double dblSum = 0d;
            var useDouble = false;
            var hasValue = false;

            foreach (DataRow row in table.Rows)
            {
                var val = row[col];
                if (val == null || val == DBNull.Value) continue;
                hasValue = true;

                if (!useDouble)
                {
                    try
                    {
                        decSum += Convert.ToDecimal(val, CultureInfo.InvariantCulture);
                    }
                    catch (OverflowException)
                    {
                        useDouble = true;
                        dblSum = (double)decSum + Convert.ToDouble(val, CultureInfo.InvariantCulture);
                    }
                    catch (InvalidCastException)
                    {
                        useDouble = true;
                        dblSum += Convert.ToDouble(val, CultureInfo.InvariantCulture);
                    }
                }
                else
                {
                    dblSum += Convert.ToDouble(val, CultureInfo.InvariantCulture);
                }
            }

            if (!hasValue) continue;

            var formatted = useDouble
                ? dblSum.ToString("#,##0.####", CultureInfo.CurrentCulture)
                : decSum.ToString("#,##0.####", CultureInfo.CurrentCulture);
            result.Add(new NumericColumnSummary(col.ColumnName, formatted));
        }

        return result;
    }

    private static bool IsNumericType(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t == typeof(sbyte) || t == typeof(byte)
            || t == typeof(short) || t == typeof(ushort)
            || t == typeof(int) || t == typeof(uint)
            || t == typeof(long) || t == typeof(ulong)
            || t == typeof(float) || t == typeof(double)
            || t == typeof(decimal);
    }

    private sealed record NumericColumnSummary(string ColumnName, string SumText);

    private void SetBusy(bool busy, string? status = null)
    {
        RunBtn.IsEnabled = !busy;
        TestConnBtn.IsEnabled = !busy;
        if (CallApiBtn != null) CallApiBtn.IsEnabled = !busy;
        if (status != null) StatusText.Text = status;
    }

    private async void CallApiBtn_Click(object sender, RoutedEventArgs e)
    {
        var method = (ApiMethodCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "GET";
        var url = ApiUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url))
        {
            MessageBox.Show("Vui lòng nhập URL API.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var rawTable = string.IsNullOrWhiteSpace(ApiTableBox.Text)
            ? $"api_data_{DateTime.Now:HHmmss}"
            : ApiTableBox.Text.Trim();
        var headers = ApiHeadersBox.Text;
        var body = ApiBodyBox.Text;

        SetBusy(true, $"Calling {method} API...");
        var sw = Stopwatch.StartNew();
        try
        {
            var table = await DbHelper.CallApiAsDataTableAsync(method, url, headers, body);
            var savedTableName = await Task.Run(() =>
                DbHelper.SaveResultAsTable(rawTable, $"API {method}", url, table));
            sw.Stop();

            LocalTableBox.Text = savedTableName;
            ApiTableBox.Text = savedTableName;
            DisplayResultTable(table, sw.ElapsedMilliseconds);
            RefreshLists();
            StatusText.Text = $"API {method}: {table.Rows.Count:N0} rows saved to '{savedTableName}' ({sw.ElapsedMilliseconds} ms).";
        }
        catch (Exception ex)
        {
            ShowError("Call API Error", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string SafeFileName(string name) =>
        string.IsNullOrWhiteSpace(name) ? "export" : string.Concat(name.Trim().Split(System.IO.Path.GetInvalidFileNameChars()));

    private async void LoadSchemaBtn_Click(object sender, RoutedEventArgs e)
    {
        var connStr = ConnStrBox.Text.Trim();
        if (string.IsNullOrEmpty(connStr))
        {
            MessageBox.Show("Please enter a connection string.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        LoadSchemaBtn.IsEnabled = false;
        SetBusy(true, $"Đang đọc cấu trúc {SelectedDbType}...");
        try
        {
            _loadedSchemas = await DbHelper.LoadSchemaAsync(SelectedDbType, connStr);
            var savedAt = DbHelper.SaveCachedSchema(SelectedDbType, connStr, _loadedSchemas);
            ApplySchemaFilter();
            var colCount = _loadedSchemas.Sum(t => t.Columns.Count);
            LoadSchemaBtn.Content = "Lấy lại cấu trúc DB";
            SchemaStatusText.Text = $"Đã lưu schema: {_loadedSchemas.Count:N0} bảng/view ({colCount:N0} cột) • {savedAt}";
            StatusText.Text = $"Loaded & cached schema: {_loadedSchemas.Count:N0} tables/views.";
        }
        catch (Exception ex)
        {
            ShowError("Load DB Schema Error", ex);
        }
        finally
        {
            LoadSchemaBtn.IsEnabled = true;
            SetBusy(false);
        }
    }

    private void LoadCachedSchemaForCurrentConnection()
    {
        if (ConnStrBox == null || SchemaTreeView == null) return;
        var connStr = ConnStrBox.Text.Trim();
        try
        {
            var cached = DbHelper.GetCachedSchema(SelectedDbType, connStr);
            if (cached != null)
            {
                _loadedSchemas = cached.Value.Schemas;
                ApplySchemaFilter();
                var colCount = _loadedSchemas.Sum(t => t.Columns.Count);
                LoadSchemaBtn.Content = "Lấy lại cấu trúc DB";
                SchemaStatusText.Text = $"Từ cache: {_loadedSchemas.Count:N0} bảng/view ({colCount:N0} cột) • {cached.Value.UpdatedAt}";
            }
            else
            {
                _loadedSchemas = [];
                ApplySchemaFilter();
                LoadSchemaBtn.Content = "Đọc cấu trúc DB";
                SchemaStatusText.Text = "Chưa có schema cho connection này. Bấm 'Đọc cấu trúc DB'.";
            }
        }
        catch
        {
            _loadedSchemas = [];
            ApplySchemaFilter();
        }
    }

    private void SchemaSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplySchemaFilter();

    private void ClearSchemaSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SchemaSearchBox.Clear();
        SchemaSearchBox.Focus();
    }

    private void ApplySchemaFilter()
    {
        var kw = SchemaSearchBox?.Text.Trim() ?? "";
        if (string.IsNullOrEmpty(kw))
        {
            SchemaTreeView.ItemsSource = _loadedSchemas;
            return;
        }

        var filtered = new List<DbTableSchema>();
        foreach (var tbl in _loadedSchemas)
        {
            if (tbl.FullName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(tbl);
            }
            else
            {
                var matchingCols = tbl.Columns.Where(c => c.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matchingCols.Count > 0)
                    filtered.Add(new DbTableSchema(tbl.FullName, tbl.TableName, matchingCols));
            }
        }
        SchemaTreeView.ItemsSource = filtered;
    }

    private void SchemaTreeView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SchemaTreeView.SelectedItem is DbTableSchema tbl)
            InsertTextIntoSqlBox(tbl.FullName);
        else if (SchemaTreeView.SelectedItem is DbColumnInfo col)
            InsertTextIntoSqlBox(col.Name);
    }

    private void InsertSchemaItem_Click(object sender, RoutedEventArgs e)
    {
        if (SchemaTreeView.SelectedItem is DbTableSchema tbl)
            InsertTextIntoSqlBox(tbl.FullName);
        else if (SchemaTreeView.SelectedItem is DbColumnInfo col)
            InsertTextIntoSqlBox(col.Name);
    }

    private void GenerateSelectFromSchema_Click(object sender, RoutedEventArgs e)
    {
        if (SchemaTreeView.SelectedItem is not DbTableSchema tbl)
        {
            MessageBox.Show("Hãy chọn một bảng trong DB Schema.", "ToolsDA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cols = tbl.Columns.Count > 0 && tbl.Columns.Count <= 25
            ? string.Join(", ", tbl.Columns.Select(c => c.Name))
            : "*";

        var sql = SelectedDbType == "Oracle"
            ? $"SELECT {cols}\nFROM {tbl.FullName}\nFETCH FIRST 100 ROWS ONLY;"
            : $"SELECT {cols}\nFROM {tbl.FullName}\nLIMIT 100;";

        _suppressSqlSuggest = true;
        SqlBox.Text = sql;
        SqlBox.CaretIndex = sql.Length;
        _suppressSqlSuggest = false;
        SqlSuggestPopup.IsOpen = false;
        SqlBox.Focus();
    }

    private void InsertTextIntoSqlBox(string text)
    {
        _suppressSqlSuggest = true;
        var caret = SqlBox.CaretIndex;
        SqlBox.SelectedText = text;
        SqlBox.CaretIndex = caret + text.Length;
        SqlBox.SelectionLength = 0;
        _suppressSqlSuggest = false;
        SqlBox.Focus();
    }

    private void SqlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSqlSuggest || !SqlBox.IsKeyboardFocusWithin)
            return;

        UpdateSqlSuggestions(forceOpen: false);
    }

    private void SqlBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            UpdateSqlSuggestions(forceOpen: true);
            return;
        }

        if (!SqlSuggestPopup.IsOpen)
            return;

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (SqlSuggestList.Items.Count > 0)
            {
                var next = Math.Min(SqlSuggestList.SelectedIndex + 1, SqlSuggestList.Items.Count - 1);
                SqlSuggestList.SelectedIndex = next;
                SqlSuggestList.ScrollIntoView(SqlSuggestList.SelectedItem);
            }
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            if (SqlSuggestList.Items.Count > 0)
            {
                var prev = Math.Max(SqlSuggestList.SelectedIndex - 1, 0);
                SqlSuggestList.SelectedIndex = prev;
                SqlSuggestList.ScrollIntoView(SqlSuggestList.SelectedItem);
            }
        }
        else if (e.Key == Key.Tab || e.Key == Key.Enter)
        {
            if (SqlSuggestList.SelectedItem != null)
            {
                e.Handled = true;
                AcceptSelectedSuggestion();
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SqlSuggestPopup.IsOpen = false;
        }
    }

    private void SqlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!SqlSuggestPopup.IsKeyboardFocusWithin && !SqlSuggestList.IsMouseOver)
            SqlSuggestPopup.IsOpen = false;
    }

    private void SqlSuggestList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => AcceptSelectedSuggestion();

    private void SqlSuggestList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Tab)
        {
            e.Handled = true;
            AcceptSelectedSuggestion();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SqlSuggestPopup.IsOpen = false;
            SqlBox.Focus();
        }
    }

    private void UpdateSqlSuggestions(bool forceOpen)
    {
        var text = SqlBox.Text;
        var caret = Math.Clamp(SqlBox.CaretIndex, 0, text.Length);

        int start = caret;
        while (start > 0 && IsSqlIdentChar(text[start - 1]))
            start--;

        var token = text[start..caret];
        if (!forceOpen && string.IsNullOrEmpty(token))
        {
            SqlSuggestPopup.IsOpen = false;
            return;
        }

        var suggestions = BuildSqlSuggestions(text, token, out int replaceOffset);
        if (suggestions.Count == 0)
        {
            SqlSuggestPopup.IsOpen = false;
            return;
        }

        _suggestReplaceStart = start + replaceOffset;
        _suggestReplaceLength = caret - _suggestReplaceStart;

        SqlSuggestList.ItemsSource = suggestions;
        SqlSuggestList.SelectedIndex = 0;

        var rect = SqlBox.GetRectFromCharacterIndex(caret);
        if (rect != Rect.Empty)
        {
            SqlSuggestPopup.HorizontalOffset = rect.Left;
            SqlSuggestPopup.VerticalOffset = rect.Bottom + 4;
        }
        SqlSuggestPopup.IsOpen = true;
    }

    private List<SqlSuggestionItem> BuildSqlSuggestions(string fullSql, string token, out int replaceOffset)
    {
        replaceOffset = 0;
        var items = new List<SqlSuggestionItem>();
        var dotIdx = token.LastIndexOf('.');

        var tblBg = new SolidColorBrush(Color.FromRgb(236, 253, 245));
        var tblFg = new SolidColorBrush(Color.FromRgb(15, 118, 110));
        var colBg = new SolidColorBrush(Color.FromRgb(224, 242, 254));
        var colFg = new SolidColorBrush(Color.FromRgb(2, 132, 199));
        var kwBg = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        var kwFg = new SolidColorBrush(Color.FromRgb(71, 85, 105));

        if (dotIdx >= 0)
        {
            var qualifier = token[..dotIdx];
            var colPrefix = token[(dotIdx + 1)..];
            replaceOffset = dotIdx + 1;

            var aliases = ExtractTableAliases(fullSql);
            DbTableSchema? targetTable = null;
            if (aliases.TryGetValue(qualifier, out var mappedTableName))
            {
                targetTable = _loadedSchemas.FirstOrDefault(t =>
                    string.Equals(t.FullName, mappedTableName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.TableName, mappedTableName, StringComparison.OrdinalIgnoreCase));
            }
            targetTable ??= _loadedSchemas.FirstOrDefault(t =>
                string.Equals(t.FullName, qualifier, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.TableName, qualifier, StringComparison.OrdinalIgnoreCase));

            if (targetTable != null)
            {
                foreach (var col in targetTable.Columns
                             .Where(c => string.IsNullOrEmpty(colPrefix) || c.Name.Contains(colPrefix, StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(c => c.Name.StartsWith(colPrefix, StringComparison.OrdinalIgnoreCase))
                             .ThenBy(c => c.Name)
                             .Take(30))
                {
                    items.Add(new SqlSuggestionItem("COL", col.Name, $"{col.DataType} • {targetTable.TableName}", colBg, colFg));
                }
                return items;
            }

            // Otherwise qualifier might be a schema name like SYSTEM.
            foreach (var tbl in _loadedSchemas
                         .Where(t => t.FullName.StartsWith(qualifier + ".", StringComparison.OrdinalIgnoreCase) &&
                                     (string.IsNullOrEmpty(colPrefix) || t.TableName.Contains(colPrefix, StringComparison.OrdinalIgnoreCase)))
                         .OrderByDescending(t => t.TableName.StartsWith(colPrefix, StringComparison.OrdinalIgnoreCase))
                         .ThenBy(t => t.TableName)
                         .Take(30))
            {
                items.Add(new SqlSuggestionItem("TBL", tbl.TableName, $"{tbl.Columns.Count} cols", tblBg, tblFg));
            }
            return items;
        }

        // Unqualified token: match tables, columns, and SQL keywords
        foreach (var tbl in _loadedSchemas
                     .Where(t => string.IsNullOrEmpty(token) ||
                                 t.FullName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                                 t.TableName.Contains(token, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(t => t.TableName.StartsWith(token, StringComparison.OrdinalIgnoreCase) ||
                                             t.FullName.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                     .ThenBy(t => t.FullName)
                     .Take(15))
        {
            items.Add(new SqlSuggestionItem("TBL", tbl.FullName, $"{tbl.Columns.Count} cols", tblBg, tblFg));
        }

        if (!string.IsNullOrEmpty(token))
        {
            var seenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tbl in _loadedSchemas)
            {
                foreach (var col in tbl.Columns)
                {
                    if (col.Name.Contains(token, StringComparison.OrdinalIgnoreCase) && seenCols.Add(col.Name))
                    {
                        items.Add(new SqlSuggestionItem("COL", col.Name, $"{col.DataType} • {tbl.TableName}", colBg, colFg));
                        if (seenCols.Count >= 12) break;
                    }
                }
                if (seenCols.Count >= 12) break;
            }
        }

        foreach (var kw in SqlKeywords
                     .Where(k => string.IsNullOrEmpty(token) || k.Contains(token, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(k => k.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                     .Take(12))
        {
            items.Add(new SqlSuggestionItem("SQL", kw, "Keyword", kwBg, kwFg));
        }

        return items.Take(30).ToList();
    }

    private static Dictionary<string, string> ExtractTableAliases(string sql)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matches = Regex.Matches(
            sql,
            @"\b(?:FROM|JOIN|INTO|UPDATE)\s+([A-Za-z0-9_$.]+)(?:\s+(?:AS\s+)?([A-Za-z0-9_]+))?",
            RegexOptions.IgnoreCase);

        foreach (Match m in matches)
        {
            var tableName = m.Groups[1].Value;
            var alias = m.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(alias) &&
                !SqlKeywords.Contains(alias, StringComparer.OrdinalIgnoreCase))
            {
                map[alias] = tableName;
            }
        }
        return map;
    }

    private void AcceptSelectedSuggestion()
    {
        if (SqlSuggestList.SelectedItem is not SqlSuggestionItem item)
            return;

        _suppressSqlSuggest = true;
        var text = SqlBox.Text;
        var start = Math.Clamp(_suggestReplaceStart, 0, text.Length);
        var len = Math.Clamp(_suggestReplaceLength, 0, text.Length - start);
        SqlBox.Text = text.Remove(start, len).Insert(start, item.InsertText);
        SqlBox.CaretIndex = start + item.InsertText.Length;
        _suppressSqlSuggest = false;
        SqlSuggestPopup.IsOpen = false;
        SqlBox.Focus();
    }

    private static bool IsSqlIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '$';

    private sealed record SqlSuggestionItem(string Kind, string InsertText, string Detail, Brush BadgeBg, Brush BadgeFg);
}
