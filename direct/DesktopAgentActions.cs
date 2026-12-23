using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Web.Script.Serialization;
using LanDesktop.Direct;

namespace LanDesktop.Controller
{
    internal static class DesktopAgentActions
    {
        private static void CheckFields(Dictionary<string, object> arguments, params string[] allowed)
        {
            foreach (string field in arguments.Keys)
                if (Array.IndexOf(allowed, field) < 0)
                    throw new ArgumentException("无法识别的参数：" + field);
        }

        private static int Integer(Dictionary<string, object> arguments, string field)
        {
            object value;
            if (!arguments.TryGetValue(field, out value) || !(value is int))
                throw new ArgumentException(field + " 必须是整数。");
            return (int)value;
        }

        private static Point Position(Dictionary<string, object> arguments, DesktopFrame frame)
        {
            Point pixel = new Point(Integer(arguments, "x"), Integer(arguments, "y"));
            Point wire;
            if (!ViewerSurface.Map(new Rectangle(0, 0, frame.Width, frame.Height), pixel, false, out wire))
                throw new ArgumentException("坐标必须位于当前截图的像素范围内。");
            return wire;
        }

        private static int Button(Dictionary<string, object> arguments)
        {
            object value;
            if (!arguments.TryGetValue("button", out value)) return 1;
            switch (value as string)
            {
                case "left": return 1;
                case "right": return 2;
                case "middle": return 3;
                default: throw new ArgumentException("button 必须是 left、right 或 middle。");
            }
        }

        private static DesktopInput[] KeyChord(Dictionary<string, object> arguments)
        {
            object value;
            IList keys = arguments.TryGetValue("keys", out value) ? value as IList : null;
            if (keys == null || keys.Count < 1 || keys.Count > 8)
                throw new ArgumentException("keys 必须是包含 1 至 8 个虚拟键码的数组。");
            var held = new HashSet<int>();
            var events = new DesktopInput[keys.Count * 2];
            for (int i = 0; i < keys.Count; i++)
            {
                object key = keys[i];
                if (!(key is int) || (int)key < 1 || (int)key > 254 || !held.Add((int)key))
                    throw new ArgumentException("虚拟键码必须是 1 至 254 之间互不重复的整数。");
                events[i] = new DesktopInput(InputKind.KeyDown, value: (int)key);
                events[events.Length - 1 - i] = new DesktopInput(InputKind.KeyUp, value: (int)key);
            }
            return events;
        }

        private static object TextResult(string text)
        {
            return new { content = new[] { new { type = "text", text = text } } };
        }

        private static string StringField(Dictionary<string, object> args, string key)
        {
            object value;
            if (!args.TryGetValue(key, out value) || !(value is string))
                throw new ArgumentException(key + " 必须是字符串。");
            return (string)value;
        }

        private static object Transfer(string name, Dictionary<string, object> args, FileTransfer files, ViewerInputQueue inputs)
        {
            if (files == null || !files.AgentClient)
                throw new InvalidOperationException("此桌面不支持 Agent 自动收发，请更新两端程序并重新连接。");
            Guid id;
            if (name == "desktop_transfer_status")
            {
                CheckFields(args, "transfer_id");
                if (!Guid.TryParseExact(StringField(args, "transfer_id"), "N", out id))
                    throw new ArgumentException("transfer_id 无效。");
            }
            else
            {
                CheckFields(args, "local_path", "remote_path", "summary", "verify_sha256", "expected_sha256");
                object verify;
                if (args.TryGetValue("verify_sha256", out verify) && !(verify is bool))
                    throw new ArgumentException("verify_sha256 必须是布尔值。");
                id = files.StartAgentFile(name == "desktop_upload_file", StringField(args, "local_path"),
                    StringField(args, "remote_path"), args.ContainsKey("summary") ? StringField(args, "summary") : "",
                    Object.Equals(verify, true), args.ContainsKey("expected_sha256") ? StringField(args, "expected_sha256") : null);
                inputs.AgentObservation();
            }
            object status = files.AgentStatus(id, 2000);
            return new { structuredContent = status, content = new[] {
                new { type = "text", text = new JavaScriptSerializer().Serialize(status) } } };
        }

        internal static object Picture(DesktopFrame frame, string state, string notice)
        {
            return new { structuredContent = new { status = state, width = frame.Width, height = frame.Height },
                content = new object[] {
                    new { type = "image", mimeType = "image/jpeg", data = Convert.ToBase64String(frame.Jpeg) },
                    new { type = "text", text = notice + frame.Width + " × " + frame.Height + " 像素" }
                } };
        }

        internal static object ClickTimeout(bool sent)
        {
            string message = sent ? "未观察到变化。请核对画面，未重复点击。" :
                "超时前未确认输入已发出。请核对画面，未重复点击。";
            return new { structuredContent = new { status = sent ? "unchanged" : "unconfirmed" },
                content = new[] { new { type = "text", text = message } } };
        }

        public static object Run(string name, Dictionary<string, object> arguments, string address,
            DesktopFrame frame, ViewerInputQueue inputs, FileTransfer files = null,
            Func<DesktopInput[], int, object> observeClick = null)
        {
            if (arguments == null) throw new ArgumentException("工具参数必须是对象。");
            if (name == "desktop_info")
            {
                CheckFields(arguments);
                return new { agent_files = files != null && files.AgentClient,
                    content = new[] { new { type = "text", text = address } } };
            }
            if (name == "desktop_upload_file" || name == "desktop_download_file" || name == "desktop_transfer_status")
                return Transfer(name, arguments, files, inputs);
            if (frame == null) throw new InvalidOperationException("正在等待被控端的首帧画面，请稍后重试。");
            Point point;
            switch (name)
            {
                case "desktop_screenshot":
                    CheckFields(arguments);
                    inputs.AgentObservation();
                    return Picture(frame, "screenshot", "");
                case "desktop_click":
                    CheckFields(arguments, "x", "y", "button", "wait_for_change", "timeout_ms", "frame_width", "frame_height");
                    object wait;
                    if (arguments.TryGetValue("wait_for_change", out wait) && !(wait is bool))
                        throw new ArgumentException("wait_for_change 必须是布尔值。");
                    int timeout = arguments.ContainsKey("timeout_ms") ? Integer(arguments, "timeout_ms") : 2000;
                    if (timeout < 100 || timeout > 5000) throw new ArgumentException("timeout_ms 范围为 100 至 5000。");
                    if ((arguments.ContainsKey("frame_width") || arguments.ContainsKey("frame_height")) &&
                        (Integer(arguments, "frame_width") != frame.Width || Integer(arguments, "frame_height") != frame.Height))
                    {
                        inputs.AgentObservation();
                        return Picture(frame, "resized", "画面尺寸已变，未点击。请按新画面重新定位。");
                    }
                    point = Position(arguments, frame);
                    int button = Button(arguments);
                    var click = new[] {
                        new DesktopInput(InputKind.ButtonDown, point.X, point.Y, button),
                        new DesktopInput(InputKind.ButtonUp, point.X, point.Y, button)
                    };
                    if (Object.Equals(wait, true))
                    {
                        if (observeClick == null) throw new InvalidOperationException("当前会话不支持观察画面。");
                        return observeClick(click, timeout);
                    }
                    inputs.EnqueueAgent(click);
                    break;
                case "desktop_move":
                    CheckFields(arguments, "x", "y");
                    point = Position(arguments, frame);
                    inputs.EnqueueAgent(new[] { new DesktopInput(InputKind.Move, point.X, point.Y) });
                    break;
                case "desktop_scroll":
                    CheckFields(arguments, "x", "y", "delta");
                    point = Position(arguments, frame);
                    int delta = Integer(arguments, "delta");
                    if (delta == 0 || delta < Int16.MinValue || delta > Int16.MaxValue)
                        throw new ArgumentException("delta 必须是 -32768 至 32767 之间的非零整数。");
                    inputs.EnqueueAgent(new[] { new DesktopInput(InputKind.Wheel, point.X, point.Y, delta) });
                    break;
                case "desktop_key":
                    CheckFields(arguments, "keys");
                    inputs.EnqueueAgent(KeyChord(arguments));
                    break;
                default:
                    throw new ArgumentException("无法识别的桌面工具。");
            }
            return TextResult("操作已加入当前桌面会话的输入队列。");
        }
    }
}
