using System.Runtime.InteropServices;
using System.Text;

namespace AcademicDebate.WinUI;

internal sealed class SqliteConnection : IDisposable
{
    private IntPtr _database;
    public long LastInsertRowId => Native.sqlite3_last_insert_rowid(_database);
    public SqliteConnection(string connectionString)
    {
        var path = connectionString["Data Source=".Length..];
        if (Native.sqlite3_open16(path, out _database) != 0) throw new InvalidOperationException("无法打开本机讨论数据库。");
    }
    public void Open() { }
    public SqliteCommand CreateCommand() => new(_database);
    public void Dispose() { if (_database != IntPtr.Zero) { Native.sqlite3_close_v2(_database); _database = IntPtr.Zero; } }
}

internal sealed class SqliteParameterCollection
{
    private readonly List<(string Name, object? Value)> _values = [];
    public void AddWithValue(string name, object? value) => _values.Add((name, value));
    internal IEnumerable<(string Name, object? Value)> Values => _values;
}

internal sealed class SqliteCommand : IDisposable
{
    private readonly IntPtr _database;
    private IntPtr _statement;
    public string CommandText { get; set; } = "";
    public SqliteParameterCollection Parameters { get; } = new();
    public SqliteCommand(IntPtr database) => _database = database;

    private void Prepare()
    {
        if (_statement != IntPtr.Zero) Native.sqlite3_finalize(_statement);
        var sql = Marshal.StringToCoTaskMemUTF8(CommandText);
        try
        {
            var code = Native.sqlite3_prepare_v2(_database, sql, -1, out _statement, IntPtr.Zero);
            if (code != 0) throw Error(code);
            foreach (var (name, value) in Parameters.Values)
            {
                var index = Native.sqlite3_bind_parameter_index(_statement, name);
                if (index == 0) continue;
                if (value is null or DBNull) Native.sqlite3_bind_null(_statement, index);
                else if (value is string text) BindText(index, text);
                else if (value is int intValue) Native.sqlite3_bind_int64(_statement, index, intValue);
                else if (value is long longValue) Native.sqlite3_bind_int64(_statement, index, longValue);
                else if (value is double doubleValue) Native.sqlite3_bind_double(_statement, index, doubleValue);
                else throw new NotSupportedException($"SQLite 参数类型不支持：{value.GetType().Name}");
            }
        }
        finally { Marshal.FreeCoTaskMem(sql); }
    }

    private void BindText(int index, string text)
    {
        var value = Marshal.StringToCoTaskMemUTF8(text);
        var code = Native.sqlite3_bind_text(_statement, index, value, -1, Native.Transient);
        Marshal.FreeCoTaskMem(value);
        if (code != 0) throw Error(code);
    }

    public int ExecuteNonQuery()
    {
        Prepare();
        var code = Native.sqlite3_step(_statement);
        if (code != Native.Done) throw Error(code);
        return Native.sqlite3_changes(_database);
    }

    public object? ExecuteScalar()
    {
        Prepare(); var code = Native.sqlite3_step(_statement);
        if (code == Native.Done) return null;
        if (code != Native.Row) throw Error(code);
        return Native.sqlite3_column_type(_statement, 0) switch
        {
            1 => Native.sqlite3_column_int64(_statement, 0),
            2 => Native.sqlite3_column_double(_statement, 0),
            3 => ReadText(_statement, 0),
            4 => ReadBlob(_statement, 0),
            _ => null
        };
    }

    private static string ReadText(IntPtr statement, int column)
    {
        var pointer = Native.sqlite3_column_text(statement, column);
        return pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer, Native.sqlite3_column_bytes(statement, column)) ?? "";
    }
    private static byte[] ReadBlob(IntPtr statement, int column)
    {
        var length = Native.sqlite3_column_bytes(statement, column);
        var result = new byte[length];
        if (length > 0) Marshal.Copy(Native.sqlite3_column_blob(statement, column), result, 0, length);
        return result;
    }

    public SqliteDataReader ExecuteReader() { Prepare(); var statement = _statement; _statement = IntPtr.Zero; return new SqliteDataReader(_database, statement); }
    internal InvalidOperationException Error(int code) => new($"SQLite 错误 {code}：{Marshal.PtrToStringUTF8(Native.sqlite3_errmsg(_database))}");
    public void Dispose() { if (_statement != IntPtr.Zero) { Native.sqlite3_finalize(_statement); _statement = IntPtr.Zero; } }
}

internal sealed class SqliteDataReader : IDisposable
{
    private readonly IntPtr _database;
    private readonly IntPtr _statement;
    public SqliteDataReader(IntPtr database, IntPtr statement) { _database = database; _statement = statement; }
    public bool Read()
    {
        var result = Native.sqlite3_step(_statement);
        if (result == Native.Row) return true;
        if (result == Native.Done) return false;
        throw new InvalidOperationException($"SQLite 读取失败：{Marshal.PtrToStringUTF8(Native.sqlite3_errmsg(_database))}");
    }
    public bool IsDBNull(int column) => Native.sqlite3_column_type(_statement, column) == 5;
    public long GetInt64(int column) => Native.sqlite3_column_int64(_statement, column);
    public int GetInt32(int column) => checked((int)GetInt64(column));
    public double GetDouble(int column) => Native.sqlite3_column_double(_statement, column);
    public string GetString(int column)
    {
        return ReadText(_statement, column);
    }
    private static string ReadText(IntPtr statement, int column)
    {
        var pointer = Native.sqlite3_column_text(statement, column);
        return pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer, Native.sqlite3_column_bytes(statement, column)) ?? "";
    }
    private static byte[] ReadBlob(IntPtr statement, int column)
    {
        var length = Native.sqlite3_column_bytes(statement, column);
        var result = new byte[length];
        if (length > 0) Marshal.Copy(Native.sqlite3_column_blob(statement, column), result, 0, length);
        return result;
    }
    public void Dispose() => Native.sqlite3_finalize(_statement);
}

internal static class Native
{
    internal const int Row = 100;
    internal const int Done = 101;
    internal static readonly IntPtr Transient = new(-1);
    [DllImport("winsqlite3.dll", CharSet = CharSet.Unicode, EntryPoint = "sqlite3_open16")] internal static extern int sqlite3_open16(string filename, out IntPtr database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2")] internal static extern int sqlite3_close_v2(IntPtr database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2")] internal static extern int sqlite3_prepare_v2(IntPtr database, IntPtr sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_parameter_index", CharSet = CharSet.Ansi)] internal static extern int sqlite3_bind_parameter_index(IntPtr statement, string name);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_null")] internal static extern int sqlite3_bind_null(IntPtr statement, int index);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_int64")] internal static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_double")] internal static extern int sqlite3_bind_double(IntPtr statement, int index, double value);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_text")] internal static extern int sqlite3_bind_text(IntPtr statement, int index, IntPtr value, int bytes, IntPtr destructor);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step")] internal static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize")] internal static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_last_insert_rowid")] internal static extern long sqlite3_last_insert_rowid(IntPtr database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_changes")] internal static extern int sqlite3_changes(IntPtr database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_type")] internal static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64")] internal static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_double")] internal static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text")] internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_blob")] internal static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes")] internal static extern int sqlite3_column_bytes(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_errmsg")] internal static extern IntPtr sqlite3_errmsg(IntPtr database);
}
