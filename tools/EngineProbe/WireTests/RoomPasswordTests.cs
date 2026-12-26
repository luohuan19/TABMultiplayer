using System;
using System.IO;
using System.Text;
using TABMP.MP;

internal static class RoomPasswordTests
{
    static void Check(bool condition)
    {
        if (!condition) throw new Exception("Unexpected room password binding");
    }

    internal static void Run()
    {
        var ticket = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        const string text = " 测试🚀 ";
        Check(RoomPassword.Bind(ticket, null) == ticket && RoomPassword.Bind(ticket, "") == ticket);
        Check(RoomPassword.Encode(null).Length == 0 && RoomPassword.Encode("").Length == 0);
        Check(RoomPassword.Encode(text).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(text)));
        Check(RoomPassword.Encode(new string('a', 256)).Length == 256);
        Check(RoomPassword.Encode(new string('中', 85) + "x").Length == 256);
        foreach (var invalid in new[] { "\uFEFFsecret", "a\0b", "a\tb", "a\n", "a\r", "\u009F",
                                        "\uD800", new string('a', 257), new string('中', 86) })
        {
            try { RoomPassword.Bind(ticket, invalid); }
            catch (InvalidDataException error) when (!error.Message.Contains(invalid)) { continue; }
            throw new Exception("Accepted invalid room password");
        }

        // Independent PBKDF2-HMAC-SHA256 vector using the GUID's .NET byte
        // order, 600000 iterations, UTF-8 with the original spaces and no BOM.
        var expected = new Guid(Convert.FromHexString("FE72EC15C34313E4686227DF4AD3903A"));
        var bound = RoomPassword.Bind(ticket, text);
        Check(bound == expected && bound != ticket);
        Check(RoomPassword.Bind(ticket, text.Trim()) != bound);
        Check(RoomPassword.Bind(Guid.Parse("00112233-4455-6677-8899-aabbccddeef0"), text) != bound);
        foreach (var world in new[] { null, new byte[32] })
        {
            var hello = new byte[RoomProbe.HelloSize];
            var nonce = RoomProbe.Nonce();
            var proof = RoomProbe.Mac(bound, RoomProbe.Step.Client, hello, nonce, 0, world);
            Check(RoomProbe.Matches(proof, RoomProbe.Mac(expected, RoomProbe.Step.Client, hello, nonce, 0, world)));
            Check(!RoomProbe.Matches(proof, RoomProbe.Mac(ticket, RoomProbe.Step.Client, hello, nonce, 0, world)));
        }
    }
}
