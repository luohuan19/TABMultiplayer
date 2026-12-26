using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TABMP.MP
{
    // Both preflight and game admission use RoomProbe.Mac(Guid, ...). Bind
    // each random seat once, before starting the network handshake, and keep
    // the original ticket format and the password-free path unchanged.
    internal static class RoomPassword
    {
        const int MaxBytes = 256;
        const int Iterations = 600000;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static byte[] Encode(string password)
        {
            if (string.IsNullOrEmpty(password)) return Array.Empty<byte>();
            const string error = "房间密码须为有效的 UTF-8 文本，不能包含控制字符或 BOM，最多 256 字节。";
            if (password.Length > MaxBytes) throw new InvalidDataException(error);
            foreach (char c in password)
                if (char.IsControl(c) || c == '\uFEFF') throw new InvalidDataException(error);
            try
            {
                if (Utf8.GetByteCount(password) > MaxBytes) throw new InvalidDataException(error);
                return Utf8.GetBytes(password);
            }
            catch (EncoderFallbackException) { throw new InvalidDataException(error); }
        }

        internal static Guid Bind(Guid ticket, string password)
        {
            if (string.IsNullOrEmpty(password)) return ticket;
            if (ticket == Guid.Empty) throw new InvalidDataException("席位无效。");
            byte[] bytes = Encode(password);
            byte[] salt = ticket.ToByteArray();
            byte[] key = null;
            try
            {
                using (var derive = new Rfc2898DeriveBytes(bytes, salt, Iterations, HashAlgorithmName.SHA256))
                {
                    key = derive.GetBytes(16);
                    return new Guid(key);
                }
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
                Array.Clear(salt, 0, salt.Length);
                if (key != null) Array.Clear(key, 0, key.Length);
            }
        }
    }
}
