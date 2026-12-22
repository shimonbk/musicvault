using System.Text.Json;

namespace MusicVault;

public sealed partial class Vault
{
    public void RestorePreferences(long profile, bool light, object desktop, object? readers, object? explorer)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        void Apply(string sql, params object[] values)
        {
            using var cmd = Command(db, sql, values);
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
        Apply("UPDATE preferences SET light=$p0", light);
        Apply("INSERT OR REPLACE INTO ui_preferences VALUES(NULL,'desktop',$p0)", JsonSerializer.Serialize(desktop));
        Apply("DELETE FROM ui_preferences WHERE profile=$p0 AND name IN ('readers','explorer')", profile);
        if (readers != null)
            Apply("INSERT INTO ui_preferences VALUES($p0,'readers',$p1)", profile, JsonSerializer.Serialize(readers));
        if (explorer != null)
            Apply("INSERT INTO ui_preferences VALUES($p0,'explorer',$p1)", profile, JsonSerializer.Serialize(explorer));
        tx.Commit();
    }
}
