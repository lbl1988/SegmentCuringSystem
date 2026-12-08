using System.Security.Cryptography;
using System.Text;

namespace HydraulicMonitor.Application.Auth;

/// <summary>
/// 密码哈希工具（规格书 9.2）：
///   PBKDF2-SHA256，210000 次迭代，16 字节随机盐，32 字节输出。
///   自描述格式："PBKDF2$210000$&lt;saltB64&gt;$&lt;hashB64&gt;"。
///   比较使用固定时间，避免时序侧信道。
/// </summary>
public static class PasswordHasher
{
    public const string AlgorithmTag = "PBKDF2";
    public const int Iterations = 210_000;
    public const int SaltSizeBytes = 16;
    public const int HashSizeBytes = 32;

    /// <summary>用给定密码生成自描述哈希串。</summary>
    public static string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length == 0)
        {
            throw new ArgumentException("密码不能为空。", nameof(password));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            HashSizeBytes);

        return Format(Iterations, salt, hash);
    }

    /// <summary>固定时间比较密码与已存储的自描述哈希串。</summary>
    public static bool Verify(string password, string storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(storedHash))
        {
            return false;
        }

        if (!TryParse(storedHash, out var iterations, out var salt, out var expectedHash))
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actual, expectedHash);
    }

    private static string Format(int iterations, byte[] salt, byte[] hash) =>
        $"{AlgorithmTag}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";

    private static bool TryParse(
        string stored,
        out int iterations,
        out byte[] salt,
        out byte[] hash)
    {
        iterations = 0;
        salt = Array.Empty<byte>();
        hash = Array.Empty<byte>();

        var parts = stored.Split('$');
        if (parts.Length != 4) return false;
        if (!string.Equals(parts[0], AlgorithmTag, StringComparison.Ordinal)) return false;
        if (!int.TryParse(parts[1], out iterations) || iterations <= 0) return false;

        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length >= 8 && hash.Length >= 16;
    }
}
