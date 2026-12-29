using Microsoft.Data.Sqlite;
using System.IO;
using System.Runtime.CompilerServices;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.Services;

internal static class StartupDiagnostics
{
    internal static int Check(string[] args)
    {
        var target = UpdateTarget.Current.Id;
        if (args.Length != 2 || args[1] != target) return 41;

        try
        {
            return CheckSqlite();
        }
        catch (Exception error) when (error is System.Data.Common.DbException or TypeInitializationException
            or TypeLoadException or MissingMethodException or FileNotFoundException or FileLoadException
            or BadImageFormatException)
        {
            return 42;
        }
    }

    // Keep the outer exception filter loadable even if the managed provider is absent.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckSqlite()
    {
        using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1";
        return command.ExecuteScalar() is 1L ? 0 : 42;
    }
}
