using System;
using System.Windows.Forms;
using LanDesktop.Direct;

internal static class TagentWindowTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("Tagent settings: " + message);
    }

    private static T Find<T>(Control parent, string name) where T : Control
    {
        foreach (Control child in parent.Controls)
        {
            // The local tab has fields with the same accessible names.
            if (Object.Equals(child.Tag, TagentMode.Local)) continue;
            if (child is T && child.AccessibleName == name) return (T)child;
            var nested = Find<T>(child, name);
            if (nested != null) return nested;
        }
        return null;
    }

    private static void Choose(ComboBox providers, string name)
    {
        for (int i = 0; i < providers.Items.Count; i++)
            if (providers.GetItemText(providers.Items[i]).Contains(name))
            {
                providers.SelectedIndex = i;
                return;
            }
        throw new Exception("Missing Tagent provider: " + name);
    }

    private static void Reopen(TagentWindow original, string name, bool locked)
    {
        var saved = original.Draft();
        Check(saved.Mode == TagentMode.Online && saved.Endpoint == Find<TextBox>(original, "接口地址").Text &&
            saved.Model == Find<TextBox>(original, "模型 ID").Text &&
            saved.KeyVariable == Find<TextBox>(original, "密钥环境变量").Text, "snapshot " + name);
        using (var window = new TagentWindow(saved, false))
        {
            var providers = Find<ComboBox>(window, "服务商");
            var draft = window.Draft();
            Check(providers.GetItemText(providers.SelectedItem).Contains(name) &&
                Find<TextBox>(window, "接口地址").ReadOnly == locked && draft.Mode == TagentMode.Online &&
                draft.Endpoint == saved.Endpoint && draft.Model == saved.Model && draft.KeyVariable == saved.KeyVariable,
                "restore " + name);
        }
    }

    // Drive the controls without showing a window, applying settings or accessing a service.
    public static void Run()
    {
        using (var window = new TagentWindow(new TagentSettings { Mode = TagentMode.Online }, false))
        {
            var providers = Find<ComboBox>(window, "服务商");
            var endpoint = Find<TextBox>(window, "接口地址");
            var model = Find<TextBox>(window, "模型 ID");
            var key = Find<TextBox>(window, "密钥环境变量");
            Check(providers != null && providers.DropDownStyle == ComboBoxStyle.DropDownList &&
                endpoint != null && model != null && key != null, "online provider controls");

            Choose(providers, "DeepSeek");
            Check(endpoint.ReadOnly && endpoint.Text == "https://api.deepseek.com" &&
                key.Text == "DEEPSEEK_API_KEY" && model.Text == "deepseek-flash", "DeepSeek preset");
            model.Text = "deepseek-draft";
            key.Text = "TEST_DEEPSEEK";
            Choose(providers, "Qwen");
            Check(endpoint.ReadOnly && endpoint.Text == "https://dashscope.aliyuncs.com/compatible-mode/v1" &&
                key.Text == "DASHSCOPE_API_KEY" && model.Text == "qwen-plus", "Qwen preset");
            model.Text = "qwen-draft";
            key.Text = "TEST_QWEN";
            Choose(providers, "Kimi");
            Check(endpoint.ReadOnly && endpoint.Text == "https://api.moonshot.cn/v1" &&
                key.Text == "MOONSHOT_API_KEY" && model.Text == "kimi-k3.1-pro", "Kimi preset");
            Choose(providers, "智谱");
            Check(endpoint.ReadOnly && endpoint.Text == "https://open.bigmodel.cn/api/paas/v4" &&
                key.Text == "ZAI_API_KEY" && model.Text == "glm-5.4", "GLM preset");
            Choose(providers, "OpenAI");
            Check(endpoint.ReadOnly && endpoint.Text == "https://api.openai.com/v1" &&
                key.Text == "OPENAI_API_KEY" && model.Text != "qwen-draft", "OpenAI preset");
            Choose(providers, "自定义");
            Check(!endpoint.ReadOnly && endpoint.Text == "" && model.Text == "" && key.Text == "", "empty custom draft");
            endpoint.Text = "https://example.invalid/v1";
            model.Text = "custom-draft";
            key.Text = "TEST_CUSTOM";
            Choose(providers, "DeepSeek");
            Check(model.Text == "deepseek-draft" && key.Text == "TEST_DEEPSEEK", "retain DeepSeek edits");
            Choose(providers, "Qwen");
            Check(model.Text == "qwen-draft" && key.Text == "TEST_QWEN", "retain Qwen edits");
            Reopen(window, "Qwen", true);
            Choose(providers, "自定义");
            Check(endpoint.Text == "https://example.invalid/v1" && model.Text == "custom-draft" &&
                key.Text == "TEST_CUSTOM", "retain custom edits");
            Reopen(window, "自定义", false);
        }
        Console.WriteLine("Passed Tagent online provider selection and draft isolation checks.");
    }
}
