using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace LanDesktop.Controller
{
    // Length-prefixed UTF-8 JSON shared by the local pipe and project TLS stream.
    internal static class JsonPacket
    {
        internal const int RequestLimit = 2 * 1024 * 1024; // 256 KiB of text, including JSON escapes.
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static void Write(Stream stream, object value, int limit)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 24 };
            byte[] bytes = Utf8.GetBytes(json.Serialize(value));
            if (bytes.Length > limit) throw new InvalidDataException("MCP 消息超过大小限制。");
            byte[] header = BitConverter.GetBytes(bytes.Length);
            stream.Write(header, 0, header.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        internal static Dictionary<string, object> Read(Stream stream, int limit)
        {
            byte[] header = ReadBytes(stream, 4);
            int size = BitConverter.ToInt32(header, 0);
            if (size < 2 || size > limit) throw new InvalidDataException("无效的MCP 消息长度。");
            byte[] bytes = ReadBytes(stream, size);
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 24 };
                var result = json.DeserializeObject(Utf8.GetString(bytes)) as Dictionary<string, object>;
                if (result == null) throw new InvalidDataException("MCP 消息格式错误。");
                return result;
            }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is InvalidOperationException || ex is FormatException ||
                    ex is OverflowException)) throw;
                throw new InvalidDataException("MCP 消息格式错误。", ex);
            }
        }

        private static byte[] ReadBytes(Stream stream, int size)
        {
            byte[] buffer = new byte[size];
            int offset = 0;
            while (offset < size)
            {
                int count = stream.Read(buffer, offset, size - offset);
                if (count == 0) throw new EndOfStreamException("MCP 会话已关闭。");
                offset += count;
            }
            return buffer;
        }
    }
}
