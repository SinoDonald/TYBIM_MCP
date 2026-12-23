using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;

namespace Tybim.Revit.Addin.Chat
{
    public sealed class ChatPanel : UserControl, IDisposable
    {
        private readonly ComboBox provider = new ComboBox { MinHeight = 30 };
        private readonly ComboBox model = new ComboBox { IsEditable = false, MinHeight = 30 };
        private readonly PasswordBox apiKey = new PasswordBox { MinHeight = 30 };
        private readonly ComboBox codexPath = new ComboBox { IsEditable = false, MinHeight = 28 };
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray };
        private readonly TextBlock authHint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock turnStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Visibility = Visibility.Collapsed };
        private readonly TextBox input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly StackPanel messages = new StackPanel();
        private readonly ScrollViewer scroll;
        private readonly StackPanel approval = new StackPanel { Visibility = Visibility.Collapsed, Background = new SolidColorBrush(Color.FromRgb(255, 247, 222)), Margin = new Thickness(0, 6, 0, 6) };
        private readonly WrapPanel approvalActions = new WrapPanel { Visibility = Visibility.Collapsed, Background = new SolidColorBrush(Color.FromRgb(255, 247, 222)), Margin = new Thickness(0, 0, 0, 6) };
        private readonly Button connect = Button("連線／取得模型");
        private readonly Button login = Button("登入 Codex");
        private readonly Button reopenLogin = Button("開啟 Codex 登入頁");
        private readonly Action<string> launchUrl;
        private bool loginStarting;
        private readonly Button logout = Button("登出／清除金鑰");
        private readonly Button send = Button("送出");
        private readonly Button stop = Button("停止");
        private readonly Button reset = Button("新對話");
        private readonly Button attach = Button("加入附件");
        private readonly StackPanel attachmentList = new StackPanel();
        private readonly List<string> attachmentPaths = new List<string>();
        private ChatLaunchSettings launch;
        private ChatPreferences preferences;
        private ChatProcessClient client;
        private TextBox currentAnswer;
        private bool answerPending;
        private bool turnHadToolError;
        private readonly Stopwatch turnWatch = new Stopwatch();
        private readonly DispatcherTimer progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private string progressPhase;
        private string connectedProvider;
        private string connectedModel;
        private string approvalId;
        private string loginUrl;
        private bool busy;
        private bool changing;
        private bool disposed;
        private bool serviceAvailable = true;
        private string Provider => new[] { "codex", "claude", "gemini" }[Math.Max(0, provider.SelectedIndex)];
        private string SelectedModel => model.SelectedItem as string ?? "";
        private string SelectedCodex => codexPath.SelectedItem as string ?? "";
        private static Button Button(string caption) => new Button { Content = caption, Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(0, 0, 6, 4), MinHeight = 30 };
        private static TextBlock Label(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4), Foreground = Brushes.DimGray };

        public ChatPanel(string configPath) : this(configPath, OpenUrl) { }
        internal ChatPanel(string configPath, Action<string> launchUrl)
        {
            this.launchUrl = launchUrl;
            progressTimer.Tick += (_, __) => { if (progressPhase != null) UpdateAnswerProgress(progressPhase); };
            Background = new SolidColorBrush(Color.FromRgb(246, 248, 251));
            FontFamily = new FontFamily("Microsoft JhengHei UI"); FontSize = 13;
            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Content = root;
            // Settings, history and confirmation details share a bounded viewport.
            // Auto-sized settings/details must never push actions below the pane.
            var body = new StackPanel();
            var header = new StackPanel(); body.Children.Add(header);
            header.Children.Add(new TextBlock { Text = "TYBIM AI 助手", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(25, 56, 86)), Margin = new Thickness(0, 0, 0, 8) });
            provider.Items.Add("Codex · ChatGPT 登入"); provider.Items.Add("Claude · API Key"); provider.Items.Add("Gemini · API Key");
            var settings = new StackPanel();
            settings.Children.Add(provider);
            settings.Children.Add(Label("模型（連線後取得，請從清單選擇）")); settings.Children.Add(model);
            settings.Children.Add(Label("Claude／Gemini API Key（本機加密儲存）")); settings.Children.Add(apiKey);
            settings.Children.Add(Label("Codex 執行檔（自動偵測，請從清單選擇）")); settings.Children.Add(codexPath);
            header.Children.Add(new Expander { Header = "連線設定", IsExpanded = true, Content = settings, Margin = new Thickness(0, 6, 0, 6) });
            var controls = new WrapPanel(); controls.Children.Add(connect); controls.Children.Add(login); controls.Children.Add(logout); settings.Children.Add(controls);
            settings.Children.Add(authHint); settings.Children.Add(status);
            reopenLogin.Visibility = Visibility.Collapsed;
            settings.Children.Add(reopenLogin);
            header.Children.Add(turnStatus);
            reopenLogin.Click += (_, e) =>
            {
                e.Handled = true;
                try { if (loginUrl != null) this.launchUrl(loginUrl); }
                catch (Exception ex) { status.Text = ex.Message; }
            };
            messages.Margin = new Thickness(0, 8, 0, 8);
            body.Children.Add(messages); body.Children.Add(approval);
            scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            root.Children.Add(scroll);
            var footer = new StackPanel();
            footer.Children.Add(approvalActions);
            // On extremely short panes the footer itself remains scrollable.
            var footerScroll = new ScrollViewer { Content = footer, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(footerScroll, 1); root.Children.Add(footerScroll);
            SizeChanged += (_, e) => footerScroll.MaxHeight = Math.Max(0, (e.NewSize.Height - 24) / 2);
            footer.Children.Add(input);
            footer.Children.Add(attachmentList);
            footer.Children.Add(new TextBlock { Text = "支援圖片／UTF-8 文字；附件隨送出傳給所選 AI。", FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray });
            attach.ToolTip = "PNG／JPG／WebP、UTF-8 TXT／MD／CSV／JSON；最多 4 個、單檔 4 MiB（文字 256 KiB）、合計 8 MiB。PDF、Office、DWG 請先轉圖片或文字。";
            attach.Click += (_, __) =>
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "支援的附件|*.png;*.jpg;*.jpeg;*.webp;*.txt;*.md;*.csv;*.json" };
                if (picker.ShowDialog() != true) return;
                try { AddAttachments(picker.FileNames); }
                catch (Exception ex) { AddMessage("系統", ex.Message); }
            };
            var sendButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; sendButtons.Children.Add(send); sendButtons.Children.Add(stop); footer.Children.Add(sendButtons);
            sendButtons.Children.Add(attach);
            sendButtons.Children.Add(reset);
            footer.Children.Add(new TextBlock { Text = "Enter 送出 · Shift+Enter 換行｜修改前顯示預覽，完成後請自行儲存模型。", FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray });
            connect.Click += async (_, __) => await Run(Connect);
            login.Click += async (_, e) => { e.Handled = true; await Run(Login); };
            logout.Click += async (_, __) => await Run(async () =>
            {
                if (busy || launch == null) return;
                if (Provider == "codex" && (client == null || connectedProvider != Provider)) await Connect();
                if (client != null && connectedProvider == Provider) await client.Request("logout");
                ClearLoginLink();
                apiKey.Password = ""; preferences.SetKey(Provider, ""); preferences.Save(launch.StateDirectory);
                model.Items.Clear(); connectedProvider = null;
                status.Text = Provider == "codex" ? "已登出此面板的 Codex 帳號。" : "已清除此面板儲存的 API Key。";
            });
            send.Click += async (_, __) => await Run(Send);
            stop.Click += async (_, __) => await Run(async () => { status.Text = "停止後續動作；已送出的 Revit 交易會等待結果。"; if (client != null) await client.Request("cancel"); });
            reset.Click += async (_, __) => await Run(async () => { if (client != null) await client.Request("reset"); messages.Children.Clear(); attachmentPaths.Clear(); RenderAttachments(); currentAnswer = null; turnStatus.Visibility = Visibility.Collapsed; status.Text = "已開始新對話。"; });
            input.PreviewKeyDown += async (_, e) => { if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; await Run(Send); } };
            provider.SelectionChanged += (_, __) => SwitchProvider();
            try
            {
                launch = ChatLaunchSettings.Load(configPath);
                preferences = ChatPreferences.Load(launch.StateDirectory);
                foreach (var path in launch.FindCodexCandidates(preferences.CodexExecutable)) codexPath.Items.Add(path);
                if (codexPath.Items.Count > 0) codexPath.SelectedIndex = 0;
                provider.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "codex", "claude", "gemini" }, preferences.Provider));
                status.Text = "請連線並選擇模型。Codex 首次使用須另完成官方登入。";
            }
            catch (Exception ex) { status.Text = ex.Message; connect.IsEnabled = false; login.IsEnabled = false; }
            SetBusy(false);
        }
        private void AddAttachments(string[] paths)
        {
            if (busy) return;
            var next = attachmentPaths.Concat(paths.Select(Path.GetFullPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (next.Length > 4) throw new InvalidOperationException("每次最多加入 4 個附件。");
            long total = 0;
            foreach (var path in next)
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                bool image = new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(ext);
                if (!image && !new[] { ".txt", ".md", ".csv", ".json" }.Contains(ext)) throw new InvalidOperationException("不支援此附件格式；PDF、Office、DWG 請先轉成圖片或 UTF-8 文字。");
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > (image ? 4 * 1024 * 1024 : 256 * 1024)) throw new InvalidOperationException("附件不存在或超過單檔大小上限：" + file.Name);
                total += file.Length;
            }
            if (total > 8 * 1024 * 1024) throw new InvalidOperationException("附件合計不得超過 8 MiB。");
            attachmentPaths.Clear(); attachmentPaths.AddRange(next); RenderAttachments();
        }
        private void RenderAttachments()
        {
            attachmentList.Children.Clear();
            foreach (var path in attachmentPaths.ToArray())
            {
                var row = new WrapPanel();
                row.Children.Add(new TextBlock { Text = Path.GetFileName(path), ToolTip = path, TextWrapping = TextWrapping.Wrap, MaxWidth = 210 });
                var remove = Button("移除"); remove.IsEnabled = !busy;
                remove.Click += (_, __) => { if (!busy) { attachmentPaths.Remove(path); RenderAttachments(); } };
                row.Children.Add(remove); attachmentList.Children.Add(row);
            }
        }
        private void SwitchProvider()
        {
            if (changing || preferences == null) return;
            changing = true;
            try
            {
                ClearLoginLink();
                if (connectedProvider != null) { AddMessage("系統", "已切換 AI 引擎；下次送出會開始新的對話。"); connectedProvider = null; }
                preferences.Provider = Provider;
                apiKey.Password = preferences.Key(Provider);
                model.Items.Clear(); SelectModel(preferences.Models.TryGetValue(Provider, out var saved) ? saved : "", true);
                apiKey.IsEnabled = Provider != "codex";
                codexPath.IsEnabled = Provider == "codex";
                login.Content = Provider == "codex" ? "登入 Codex" : "取得 API Key";
                authHint.Text = Provider == "codex" ? "使用 ChatGPT 帳號登入；背景引擎在 Revit 外獨立執行，不需開啟 Codex 視窗。" : "使用開發者 API Key；API 用量依供應商計費，與一般聊天訂閱分開。";
                preferences.Save(launch.StateDirectory);
            }
            finally { changing = false; }
        }
        private void SavePreferences()
        {
            preferences.Provider = Provider; preferences.CodexExecutable = SelectedCodex;
            preferences.Models[Provider] = SelectedModel;
            if (Provider != "codex") preferences.SetKey(Provider, apiKey.Password);
            preferences.Save(launch.StateDirectory);
        }
        private void SelectModel(string id, bool saved)
        {
            if (saved && !string.IsNullOrWhiteSpace(id) && !model.Items.Contains(id)) model.Items.Add(id);
            model.SelectedItem = model.Items.Contains(id ?? "") ? id : model.Items.Cast<object>().FirstOrDefault();
        }
        private async Task EnsureClient()
        {
            if (client != null) return;
            var created = new ChatProcessClient();
            created.Event += message =>
            {
                if (!disposed) Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (disposed) return;
                    try { HandleEvent(message); }
                    catch (Exception ex) { status.Text = "面板訊息處理失敗：" + ex.Message; }
                }));
            };
            try { await created.Start(launch); client = created; }
            catch { created.Dispose(); throw; }
        }
        private async Task Connect()
        {
            if (busy || launch == null) return;
            SetBusy(true);
            try
            {
                SavePreferences(); await EnsureClient();
                status.Text = "連線中…";
                var wanted = SelectedModel;
                var response = await Configure(wanted);
                SavePreferences();
                status.Text = response.Value<string>("status") + " 請選擇模型後送出。";
            }
            finally { SetBusy(false); }
        }
        private async Task<JToken> Configure(string selectedModel)
        {
            ClearLoginLink(); // Reconfiguration replaces the old Codex login session.
            if (Provider == "codex" && !File.Exists(SelectedCodex)) throw new FileNotFoundException("找不到 codex.exe，請先安裝 Codex，再重新開啟 Revit 以偵測執行檔；或改用 Claude／Gemini。");
            var response = await client.Request("configure", new { provider = Provider, model = selectedModel, apiKey = Provider == "codex" ? "" : apiKey.Password, codexExecutable = SelectedCodex }, 90000);
            model.Items.Clear();
            foreach (var entry in response["models"] ?? new JArray())
            {
                var id = entry.Value<string>("id");
                if (!string.IsNullOrWhiteSpace(id) && !model.Items.Contains(id)) model.Items.Add(id);
            }
            SelectModel(response.Value<string>("selectedModel") ?? selectedModel, false);
            connectedProvider = Provider; connectedModel = SelectedModel;
            SavePreferences();
            return response;
        }
        private async Task Login()
        {
            if (busy || loginStarting || launch == null) return;
            if (Provider != "codex") { launchUrl(Provider == "claude" ? "https://console.anthropic.com/settings/keys" : "https://aistudio.google.com/apikey"); return; }
            if (loginUrl != null) { launchUrl(loginUrl); return; }
            loginStarting = true;
            try
            {
                if (client == null || connectedProvider != Provider) await Connect();
                if (client != null) await client.Request("login");
            }
            finally { loginStarting = false; }
        }
        private async Task Send()
        {
            if (busy || launch == null || string.IsNullOrWhiteSpace(input.Text)) return;
            if (string.IsNullOrWhiteSpace(SelectedModel)) { status.Text = "請先連線並選擇模型。"; return; }
            var text = input.Text.Trim();
            var outcome = "failed";
            string error = null;
            turnHadToolError = false;
            SetBusy(true);
            turnStatus.Text = "正在準備本回合…";
            try
            {
                SavePreferences(); await EnsureClient();
                if (connectedProvider != Provider || connectedModel != SelectedModel) await Configure(SelectedModel);
                var files = attachmentPaths.ToArray();
                AddMessage("你", text + (files.Length == 0 ? "" : "\n附件：" + string.Join("、", files.Select(Path.GetFileName)))); input.Clear(); currentAnswer = AddMessage("AI", "等待 AI 回應…尚未收到文字或工具指令。");
                answerPending = true;
                turnWatch.Restart(); progressTimer.Start();
                UpdateAnswerProgress("等待 AI 回應…尚未收到文字或工具指令。");
                var result = await client.Request("send", new { text, attachments = files }, 660000);
                attachmentPaths.Clear(); RenderAttachments();
                outcome = result.Value<string>("status") == "cancelled" ? "cancelled" : "completed";
            }
            catch (Exception ex) { error = ex.Message; }
            finally { CompleteTurn(outcome, error); }
        }
        private void CompleteTurn(string outcome, string error = null)
        {
            progressTimer.Stop(); turnWatch.Stop(); progressPhase = null;
            if (answerPending && currentAnswer != null) currentAnswer.Text = "此回合未收到文字回覆，請查看工具結果與下方回合狀態。";
            currentAnswer = null; answerPending = false; SetBusy(false);
            string message;
            if (outcome == "completed")
            {
                message = turnHadToolError
                    ? "本回合已結束（有工具錯誤）。請查看上方結果，確認後可輸入下一個需求。"
                    : "本回合已完成，可以輸入下一個需求。";
            }
            else if (outcome == "cancelled") message = "本回合已停止，可輸入下一個需求。已送出的操作請先核對工具結果。";
            else message = "本回合未完成：" + (error ?? "請查看工具結果。") + "\n請先處理上述原因，完成後可輸入下一個需求；修改結果不明時，先查詢原操作狀態。";
            status.Text = message;
            turnStatus.Text = message;
            turnStatus.Visibility = Visibility.Visible;
            AddMessage("回合狀態", message);
            if (serviceAvailable) input.Focus();
        }
        private void UpdateAnswerProgress(string text)
        {
            progressPhase = text;
            var display = turnWatch.IsRunning ? text + "（本回合 " + (int)turnWatch.Elapsed.TotalSeconds + " 秒）" : text;
            status.Text = display;
            turnStatus.Text = display;
            if (answerPending && currentAnswer != null) currentAnswer.Text = display;
        }
        private void HandleEvent(JObject message)
        {
            switch (message.Value<string>("event"))
            {
                case "textDelta":
                    if (string.IsNullOrEmpty(message.Value<string>("text"))) break;
                    if (currentAnswer == null) currentAnswer = AddMessage("AI", "");
                    if (answerPending) { currentAnswer.Clear(); answerPending = false; }
                    UpdateAnswerProgress("正在接收 AI 回覆…");
                    currentAnswer.AppendText(message.Value<string>("text")); scroll.ScrollToEnd(); break;
                case "status": status.Text = message.Value<string>("text"); UpdateAnswerProgress(status.Text); break;
                case "loginUrl":
                    if (Provider != "codex") break;
                    var nextUrl = message.Value<string>("url");
                    if (string.IsNullOrWhiteSpace(nextUrl)) break;
                    bool changedUrl = nextUrl != loginUrl;
                    loginUrl = nextUrl;
                    reopenLogin.Visibility = Visibility.Visible;
                    status.Text = "請在瀏覽器完成 Codex 登入，再按連線取得模型。";
                    if (changedUrl) launchUrl(loginUrl);
                    break;
                case "loginCompleted": ClearLoginLink(); break;
                case "toolStarted": status.Text = "工具執行中：" + message.Value<string>("name"); UpdateAnswerProgress(status.Text); break;
                case "toolCompleted": AddToolResult(message); break;
                case "approval": ShowApproval(message); break;
                case "approvalClosed": if (message.Value<string>("id") == approvalId) HideApproval(); break;
                case "fatal": case "disconnected":
                    ClearLoginLink();
                    status.Text = message.Value<string>("text"); connectedProvider = null;
                    var old = client; client = null; old?.Dispose(); break;
            }
        }
        private void AddToolResult(JObject message)
        {
            if (busy && message["result"]?.Value<bool?>("isError") == true) turnHadToolError = true;
            var data = message["data"];
            var caption = message.Value<string>("name");
            if (data?["createdCount"] != null) caption += " · " + data.Value<string>("status") + " · 建立 " + data.Value<int>("createdCount");
            if (data?["ready"] != null) caption += " · 可建立 " + data.Value<int>("ready") + "／略過 " + data.Value<int>("skipped");
            if (message["result"]?.Value<bool?>("isError") == true) caption += " · 錯誤";
            var body = new StackPanel();
            var images = (message["result"]?["content"] as JArray)?.OfType<JObject>().Where(item => item.Value<string>("type") == "image").ToArray() ?? Array.Empty<JObject>();
            var summary = (data ?? message["result"])?.DeepClone();
            if (summary is JObject summaryObject && summaryObject["content"] is JArray content)
                foreach (var item in content.OfType<JObject>().Where(item => item.Value<string>("type") == "image")) item["data"] = "[影像內容見下方]";
            body.Children.Add(new TextBox { Text = summary?.ToString(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            foreach (var item in images)
            {
                try
                {
                    using (var stream = new MemoryStream(Convert.FromBase64String(item.Value<string>("data"))))
                    {
                        var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 1200;
                        bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
                        body.Children.Add(new Image { Source = bitmap, MaxHeight = 420, Stretch = Stretch.Uniform, Margin = new Thickness(0, 6, 0, 0) });
                    }
                }
                catch (Exception) { body.Children.Add(new TextBlock { Text = "影像無法顯示，請查看工具結果。" }); }
            }
            messages.Children.Add(new Expander { Header = caption, Margin = new Thickness(0, 4, 0, 4), Content = body });
            scroll.ScrollToEnd();
        }
        private void ShowApproval(JObject message)
        {
            approvalId = message.Value<string>("id");
            approval.Children.Clear();
            approvalActions.Children.Clear();
            var preview = message["preview"];
            bool upstream = preview?.Value<string>("kind") == "upstream";
            approval.Children.Add(new TextBlock { Text = "確認執行操作", FontWeight = FontWeights.Bold, Margin = new Thickness(8) });
            if (upstream)
            {
                approval.Children.Add(new TextBlock { Text = $"專案：{preview?["title"]}\n工具：{preview?["tool"]}\n{preview?["note"]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) });
                approval.Children.Add(new TextBox { Text = preview?["arguments"]?.ToString(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(8) });
            }
            else approval.Children.Add(new TextBlock { Text = $"專案：{preview?["title"]}\n門型：{preview?["doorType"]}\n位置比例：{preview?["positionFraction"]}\n可建立：{preview?["ready"]}　略過：{preview?["skipped"]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 8, 8) });
            var actions = new WrapPanel { Margin = new Thickness(8, 0, 8, 4) };
            var accept = Button("執行此計畫"); var decline = Button("取消");
            var id = approvalId;
            accept.Click += async (_, __) => await Run(async () => { HideApproval(); await client.Request("approve", new { id, accepted = true }); });
            decline.Click += async (_, __) => await Run(async () => { HideApproval(); await client.Request("approve", new { id, accepted = false }); });
            actions.Children.Add(accept); actions.Children.Add(decline); approvalActions.Children.Add(actions);
            approval.Visibility = Visibility.Visible; approvalActions.Visibility = Visibility.Visible;
            status.Text = upstream ? "等待你確認操作參數。" : "等待你確認放置預覽。";
            UpdateAnswerProgress(status.Text);
            scroll.ScrollToEnd();
        }
        private void HideApproval()
        {
            approval.Visibility = Visibility.Collapsed; approvalActions.Visibility = Visibility.Collapsed; approvalId = null;
        }
        private TextBox AddMessage(string role, string text)
        {
            var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
            stack.Children.Add(new TextBlock { Text = role, FontWeight = FontWeights.SemiBold, Foreground = Brushes.SteelBlue });
            var body = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0, 3, 0, 0) };
            stack.Children.Add(body); messages.Children.Add(stack); scroll.ScrollToEnd(); return body;
        }
        private void ClearLoginLink()
        {
            loginUrl = null;
            reopenLogin.Visibility = Visibility.Collapsed;
        }
        private static void OpenUrl(string url)
        {
            var uri = new Uri(url);
            var allowed = new[] { "auth.openai.com", "chatgpt.com", "platform.claude.com", "console.anthropic.com", "aistudio.google.com" };
            if (uri.Scheme != "https" || !allowed.Contains(uri.Host)) throw new InvalidOperationException("登入網址不在允許的供應商網域。");
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        private async Task Run(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { status.Text = ex.Message; AddMessage("系統", ex.Message); }
        }
        internal void NotifyServiceState(bool available, string error = null)
        {
            if (disposed) return;
            serviceAvailable = available;
            status.Text = error ?? (available ? "AI助手 MCP 服務已啟用，請連線或繼續對話。" : "AI助手已收合，內部 MCP 服務已停止；外部AI服務由獨立按鈕控制。");
            if (!available && busy && client != null) _ = Run(async () => await client.Request("cancel"));
            SetBusy(busy);
        }
        private void SetBusy(bool value)
        {
            busy = value; provider.IsEnabled = !value; model.IsEnabled = !value; apiKey.IsEnabled = !value && Provider != "codex";
            codexPath.IsEnabled = !value && Provider == "codex"; connect.IsEnabled = !value && serviceAvailable && launch != null;
            login.IsEnabled = !value && serviceAvailable && launch != null; send.IsEnabled = !value && serviceAvailable && launch != null; reset.IsEnabled = !value && serviceAvailable && launch != null;
            logout.IsEnabled = !value && launch != null;
            stop.IsEnabled = value;
            turnStatus.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            attach.IsEnabled = !value && launch != null; RenderAttachments();
        }
        public void Dispose() { if (disposed) return; disposed = true; progressTimer.Stop(); client?.Dispose(); }
    }
}
