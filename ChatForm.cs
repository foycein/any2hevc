using Any2Hevc.Ai;

namespace Any2Hevc;

/// <summary>A small chat window with the built-in AI. Ask about the library or tell it what to do; Arabic works too.</summary>
sealed class ChatForm : Form
{
    readonly ChatSession _chat;
    readonly RichTextBox _log = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 10.5f),
        DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical,
    };
    readonly TextBox _input = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 10.5f) };
    readonly Button _send;
    CancellationTokenSource? _cts;

    public ChatForm(ChatSession chat)
    {
        _chat = chat;
        Text = "Ask the AI";
        Font = Ui.Body;
        Size = new Size(620, 640);
        MinimumSize = new Size(420, 360);
        StartPosition = FormStartPosition.CenterParent;
        Padding = new Padding(10);
        _send = Ui.Button("Send", async (_, _) => await SendAsync(), accent: true);
        _input.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Shift) return;
            e.SuppressKeyPress = true;
            await SendAsync();
        };
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 44, ColumnCount = 2, Padding = new Padding(0, 8, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_input, 0, 0);
        bottom.Controls.Add(_send, 1, 0);
        Controls.Add(_log);
        Controls.Add(bottom);
        DarkTheme.Apply(this);
        HandleCreated += (_, _) => DarkTheme.ApplyTitleBar(this);
        FormClosed += (_, _) => _cts?.Cancel();
        _chat.Confirm = q => Task.FromResult(MessageBox.Show(this, q, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes);

        foreach (var m in _chat.History.Where(m => m.Role is "user" or "assistant" && m.Content.Length > 0))
            Append(m.Role == "user" ? "You" : "AI", m.Content, m.Role == "user");
        if (_chat.History.Count == 0)
            Append("AI", "Hi! Ask me about your library, e.g. \"What are my biggest files?\", \"Why did Dune fail?\", " +
                         "\"Skip everything from Season 1 of Friends\" or \"Pause\". You can write in Arabic too.", false);
        Shown += (_, _) => _input.Focus();
    }

    void Append(string who, string text, bool mine)
    {
        _log.SelectionStart = _log.TextLength;
        _log.SelectionColor = mine ? Ui.Accent : Ui.Good;
        _log.SelectionFont = Ui.Strong;
        _log.AppendText(who + "\n");
        _log.SelectionColor = DarkTheme.Text;
        _log.SelectionFont = _log.Font;
        // Arabic replies read right to left.
        _log.SelectionAlignment = text.Any(c => c is >= '؀' and <= 'ۿ') ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _log.AppendText(text.Trim() + "\n\n");
        _log.SelectionAlignment = HorizontalAlignment.Left;
        _log.ScrollToCaret();
    }

    async Task SendAsync()
    {
        var text = _input.Text.Trim();
        if (text.Length == 0 || !_send.Enabled) return;
        _input.Clear();
        Append("You", text, true);
        _send.Enabled = false;
        _send.Text = "…";
        _cts = new CancellationTokenSource();
        try { Append("AI", await _chat.SendAsync(text, _cts.Token, note => Append("AI", note, false)), false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Append("AI", "Sorry, something went wrong: " + ex.Message, false); }
        finally
        {
            if (!IsDisposed)
            {
                _send.Enabled = true;
                _send.Text = "Send";
                _input.Focus();
            }
        }
    }
}
