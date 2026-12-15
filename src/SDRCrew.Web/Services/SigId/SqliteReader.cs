using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// Minimal read-only access to a SQLite file (the signal database). It used winsqlite3.dll, the SQLite that only Windows ships; now it uses
    /// Microsoft.Data.Sqlite with its own SQLite for every system (Windows, Linux, macOS), so the same code runs everywhere.
    /// Only what the signal database needs: open, run a query, read text / integer / real columns.
    /// </summary>
    internal sealed class SqliteReader : IDisposable
    {
        private SqliteConnection? _db;

        static SqliteReader() => SQLitePCL.Batteries_V2.Init();

        public SqliteReader(string path)
        {
            try
            {
                _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                _db.Open();
            }
            catch (Exception ex) { Dispose(); throw new InvalidOperationException("SQLite: " + ex.Message, ex); }
        }

        /// <summary>Runs a query and returns each row as an array of boxed values (long, double, string or null; a blob reads as null).</summary>
        public List<object?[]> Query(string sql)
        {
            var rows = new List<object?[]>();
            if (_db == null) throw new ObjectDisposedException(nameof(SqliteReader));
            try
            {
                using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
                using var rd = cmd.ExecuteReader();
                var n = rd.FieldCount;
                while (rd.Read())
                {
                    var r = new object?[n];
                    for (var i = 0; i < n; i++)
                    {
                        if (rd.IsDBNull(i)) { r[i] = null; continue; }
                        r[i] = rd.GetValue(i) switch { long l => l, double d => d, string s => s, _ => null };   // INTEGER, FLOAT, TEXT; BLOB -> null
                    }
                    rows.Add(r);
                }
            }
            catch (SqliteException ex) { throw new InvalidOperationException("SQLite: " + ex.Message, ex); }
            return rows;
        }

        public void Dispose() { _db?.Dispose(); _db = null; }
    }
}
