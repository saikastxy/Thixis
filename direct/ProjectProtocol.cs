using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LanDesktop.Controller;

namespace LanDesktop.Direct
{
    internal static class ProjectProtocol
    {
        // Project peers never consume the single desktop viewer slot.
        public const int Port = 45836;

        public static string NewCode()
        {
            var bytes = new byte[12];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            string hex = BitConverter.ToString(bytes).Replace("-", "");
            return hex.Insert(18, "-").Insert(12, "-").Insert(6, "-");
        }

        // The displayed code is fresh for each share. Do not accept desktop
        // credentials on this endpoint, even if the two displayed strings match.
        public static string Key(string code)
        {
            string hex = (code ?? "").Trim().Replace("-", "").ToUpperInvariant();
            if (!Regex.IsMatch(hex, @"\A[A-F0-9]{24}\z"))
                throw new ArgumentException("请填写被控端「Agent 项目」窗口中的完整项目码。");
            return "Thixis/Projects/1/" + hex;
        }

        public static Dictionary<string, object> Call(Stream stream, string name, Dictionary<string, object> args)
        {
            JsonPacket.Write(stream, new { name, arguments = args }, JsonPacket.RequestLimit);
            return JsonPacket.Read(stream, JsonPacket.RequestLimit);
        }
    }
}
