using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KeyLink.Network;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private sealed class PairingDialog
    {
        private readonly MainWindow _owner;
        private TaskCompletionSource<bool>? _decision;
        private bool _closed;

        internal ClientDialog Window { get; }

        internal PairingDialog(MainWindow owner)
        {
            _owner = owner;
            Window = new ClientDialog(owner, "设备配对", 500);
            Window.Closed += (_, _) =>
            {
                _closed = true;
                _decision?.TrySetResult(false);
            };
        }

        internal async Task<bool> AskAsync(PairingPrompt prompt, CancellationToken token)
        {
            if (_closed || token.IsCancellationRequested) return false;
            string detail = $"{prompt.Name} · {(prompt.IsMac ? "macOS" : "Windows")} · {prompt.Address}";
            if (prompt.Code is null)
            {
                return await ChooseAsync("收到配对请求", detail + "\n接受后，两台设备会显示用于核对的六位配对码。",
                    "接受请求", "拒绝").WaitAsync(token);
            }

            return await ChooseAsync("核对配对码", detail + "\n核对两台设备显示的数字。完全一致时，在两台设备上点击「确认配对」。",
                "确认配对", "取消配对", prompt).WaitAsync(token);
        }

        internal Task<bool> ChooseAsync(string title, string detail, string positive, string negative, PairingPrompt? prompt = null)
        {
            if (_closed) return Task.FromResult(false);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _decision = decision;
            var close = _owner.Action(negative, "close", () => decision.TrySetResult(false));
            AutomationProperties.SetAutomationId(close, "PairingDecline");
            var approve = _owner.Action(positive, "check", () =>
            {
                if (prompt is not null)
                    Progress("等待对方确认", "已提交本机确认。双方确认完成后会保存设备信任。");
                else if (title == "收到配对请求")
                    Progress("正在准备配对码", "请在两台设备上核对接下来显示的数字。");
                decision.TrySetResult(true);
            }, primary: true);
            AutomationProperties.SetAutomationId(approve, "PairingApprove");
            var buttons = Horizontal(8, close, approve);
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            var content = Content(title, detail);
            if (prompt?.Code is { } code)
            {
                var numbers = Text(code, 38, _owner._theme.Accent, FontWeight.Bold);
                numbers.HorizontalAlignment = HorizontalAlignment.Center;
                AutomationProperties.SetName(numbers, code);
                content.Children.Add(Frame(numbers, _owner._theme.AccentSoft, _owner._theme.Line, new Thickness(15), 10));
                content.Children.Add(new Expander
                {
                    Header = "证书指纹",
                    Content = Vertical(5,
                        Text($"本机  {prompt.LocalFingerprint}", 11, _owner._theme.Muted, wrap: true),
                        Text($"对方  {prompt.PeerFingerprint}", 11, _owner._theme.Muted, wrap: true))
                });
            }
            content.Children.Add(buttons);
            Window.Body = content;
            return decision.Task;
        }

        internal void Progress(string title, string detail, Action? cancel = null)
        {
            var content = Content(title, detail);
            if (cancel is not null)
            {
                var button = _owner.Action("取消配对", "close", cancel);
                button.HorizontalAlignment = HorizontalAlignment.Right;
                content.Children.Add(button);
            }
            Window.Body = content;
        }

        private StackPanel Content(string title, string detail)
        {
            var content = Vertical(14,
                Horizontal(9, _owner.Tile("key", 34, _owner._theme.AccentSoft, _owner._theme.Accent),
                    Text(title, 21, _owner._theme.Ink, FontWeight.Bold)),
                Text(detail, 13, _owner._theme.Muted, wrap: true));
            content.Margin = new Thickness(22);
            return content;
        }

        internal void Close()
        {
            if (!_closed) Window.Close();
        }
    }
}
