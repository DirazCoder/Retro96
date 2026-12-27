namespace Retro96;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Retro96.Engine.Network;

/// <summary>
/// Cookies on disk, laid out as Chromium does it: a SQLite table whose values are
/// AES-256-GCM encrypted under a random key that Windows DPAPI protects for this user.
/// That guards a copied file, not against other programs running as the same user.
/// </summary>
internal static class CookieDatabase
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly Lazy<CookieStore> SharedJar = new(Load);
    private static string? _savedFingerprint;

    private static string DatabasePath => Path.Combine(BrowserDataPaths.Root, "cookies.db");
    private static string KeyPath => Path.Combine(BrowserDataPaths.Root, "cookies.key");

    /// <summary>The jar shared by every window that keeps its cookies.</summary>
    public static CookieStore Jar => SharedJar.Value;

    public static void Save(bool keep)
    {
        try
        {
            if (!keep)
            {
                Delete();
                return;
            }

            var cookies = Jar.PersistentCookies();
            string fingerprint = string.Join("\n", cookies.Select(c => c.ToString()).Order());
            if (fingerprint == _savedFingerprint) return;

            byte[] key = LoadOrCreateKey();
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            Execute(connection, "DELETE FROM cookies");
            foreach (var cookie in cookies)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    "INSERT OR REPLACE INTO cookies VALUES ($host, $name, $path, $value, $expires, $secure, $hostOnly)";
                insert.Parameters.AddWithValue("$host", cookie.Domain);
                insert.Parameters.AddWithValue("$name", cookie.Name);
                insert.Parameters.AddWithValue("$path", cookie.Path);
                insert.Parameters.AddWithValue("$value", Encrypt(key, cookie.Value, Identity(cookie.Domain, cookie.Name, cookie.Path)));
                insert.Parameters.AddWithValue("$expires", cookie.Expires!.Value.Ticks);
                insert.Parameters.AddWithValue("$secure", cookie.Secure);
                insert.Parameters.AddWithValue("$hostOnly", cookie.HostOnly);
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            _savedFingerprint = fingerprint;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            DebugLog.WriteException("Save cookies", ex);
        }
    }

    public static void Clear()
    {
        Jar.ClearAll();
        try
        {
            Delete();
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            DebugLog.WriteException("Clear cookies", ex);
        }
    }

    private static void Delete()
    {
        _savedFingerprint = null;
        if (File.Exists(DatabasePath)) File.Delete(DatabasePath);
    }

    private static CookieStore Load()
    {
        var jar = new CookieStore();
        if (!File.Exists(DatabasePath)) return jar;
        try
        {
            byte[] key = LoadOrCreateKey();
            using var connection = Open();
            using var select = connection.CreateCommand();
            select.CommandText = "SELECT host_key, name, path, encrypted_value, expires_utc, is_secure, is_host_only FROM cookies";
            using var row = select.ExecuteReader();
            while (row.Read())
            {
                string host = row.GetString(0), name = row.GetString(1), path = row.GetString(2);
                var expires = new DateTime(row.GetInt64(4), DateTimeKind.Utc);
                if (expires <= DateTime.UtcNow) continue;
                try
                {
                    string value = Decrypt(key, (byte[])row[3], Identity(host, name, path));
                    jar.Restore(new Cookie(name, value, host, path, expires, row.GetBoolean(5), row.GetBoolean(6)));
                }
                catch (CryptographicException ex)
                {
                    DebugLog.WriteException($"Decrypt cookie '{name}' for {host}", ex);
                }
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            DebugLog.WriteException("Load cookies", ex);
        }
        return jar;
    }

    private static SqliteConnection Open()
    {
        Directory.CreateDirectory(BrowserDataPaths.Root);
        // Unpooled, so disposing really releases the file and Delete can remove it.
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
        connection.Open();
        Execute(connection,
            "CREATE TABLE IF NOT EXISTS cookies (host_key TEXT NOT NULL, name TEXT NOT NULL, path TEXT NOT NULL, " +
            "encrypted_value BLOB NOT NULL, expires_utc INTEGER NOT NULL, is_secure INTEGER NOT NULL, " +
            "is_host_only INTEGER NOT NULL, PRIMARY KEY (host_key, name, path))");
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static byte[] LoadOrCreateKey()
    {
        if (File.Exists(KeyPath))
        {
            try
            {
                return ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException ex)
            {
                // A key from another Windows account can't be recovered, so start over.
                DebugLog.WriteException("Read cookie key", ex);
            }
        }

        byte[] key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(BrowserDataPaths.Root);
        File.WriteAllBytes(KeyPath, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        return key;
    }

    // Authenticated with each value, so a ciphertext moved to another row fails to decrypt.
    private static byte[] Identity(string host, string name, string path) =>
        Encoding.UTF8.GetBytes(host + "\n" + name + "\n" + path);

    private static byte[] Encrypt(byte[] key, string value, byte[] identity)
    {
        byte[] plain = Encoding.UTF8.GetBytes(value);
        byte[] sealedValue = new byte[NonceSize + plain.Length + TagSize];
        RandomNumberGenerator.Fill(sealedValue.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(sealedValue.AsSpan(0, NonceSize), plain,
            sealedValue.AsSpan(NonceSize, plain.Length), sealedValue.AsSpan(NonceSize + plain.Length), identity);
        return sealedValue;
    }

    private static string Decrypt(byte[] key, byte[] sealedValue, byte[] identity)
    {
        int length = sealedValue.Length - NonceSize - TagSize;
        if (length < 0) throw new CryptographicException("Stored cookie value is truncated.");
        byte[] plain = new byte[length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(sealedValue.AsSpan(0, NonceSize), sealedValue.AsSpan(NonceSize, length),
            sealedValue.AsSpan(NonceSize + length), plain, identity);
        return Encoding.UTF8.GetString(plain);
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is SqliteException or IOException or UnauthorizedAccessException or CryptographicException;
}
