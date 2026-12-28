using Microsoft.Data.Sqlite;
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
            using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1";
            return command.ExecuteScalar() is 1L ? 0 : 42;
        }
        catch (Exception error) when (error is SqliteException or TypeInitializationException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return 42;
        }
    }
}
