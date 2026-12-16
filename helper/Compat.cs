using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace LldvBridge
{
    internal static class Compat
    {
        public static bool IsLinux() => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        public static int ProcessId => Process.GetCurrentProcess().Id;

        private static readonly char[] HexUpper = "0123456789ABCDEF".ToCharArray();
        private static readonly char[] HexLower = "0123456789abcdef".ToCharArray();

        public static string ToHexUpper(ReadOnlySpan<byte> bytes)
        {
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = HexUpper[b >> 4];
                chars[i * 2 + 1] = HexUpper[b & 0x0F];
            }
            return new string(chars);
        }

        public static string ToHexLower(ReadOnlySpan<byte> bytes)
        {
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = HexLower[b >> 4];
                chars[i * 2 + 1] = HexLower[b & 0x0F];
            }
            return new string(chars);
        }

        public static bool TryFromHexStrictUpper(string hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(hex) || (hex.Length & 1) != 0)
                return false;

            byte[] buf = new byte[hex.Length / 2];
            for (int i = 0; i < buf.Length; i++)
            {
                int hi = ParseUpperHexNibble(hex[i * 2]);
                int lo = ParseUpperHexNibble(hex[i * 2 + 1]);
                if (hi < 0 || lo < 0) return false;
                buf[i] = (byte)((hi << 4) | lo);
            }
            bytes = buf;
            return true;
        }

        public static bool TryFromHexFlexible(string hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(hex)) return false;

            Span<byte> tmp = hex.Length <= 4096 ? stackalloc byte[hex.Length / 2 + 1] : new byte[hex.Length / 2 + 1];
            int nibbleCount = 0;
            byte cur = 0;
            for (int i = 0; i < hex.Length; i++)
            {
                char c = hex[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == ':' || c == '-')
                    continue;
                int nib = ParseAnyHexNibble(c);
                if (nib < 0) return false;
                if ((nibbleCount & 1) == 0)
                {
                    cur = (byte)(nib << 4);
                }
                else
                {
                    tmp[nibbleCount >> 1] = (byte)(cur | nib);
                }
                nibbleCount++;
            }
            if (nibbleCount == 0 || (nibbleCount & 1) != 0)
                return false;
            bytes = tmp.Slice(0, nibbleCount >> 1).ToArray();
            return true;
        }

        private static int ParseUpperHexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static int ParseAnyHexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return -1;
        }
    }
}
