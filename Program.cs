using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tesseract;
using LLama;
using LLama.Common;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

internal sealed class MainForm : Form
{
    const int WM_HOTKEY = 0x0312, HOTKEY_CAPTURE = 1, HOTKEY_EXIT = 2;
    const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, Keys key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    readonly Label state = new();
    readonly TextBox answer = new();
    readonly Button go = new();
    readonly SpeechSynthesizer voice = new();
    bool busy;

    static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenVoice");
    static readonly string ModelPath = Path.Combine(Root, "qwen2.5-3b-instruct-q4_k_m.gguf");
    static readonly string TessPath = Path.Combine(Root, "tessdata");

    public MainForm()
    {
        Text = "ScreenVoice — локальный ИИ";
        Width = 700; Height = 520; StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(600, 400);

        var title = new Label { Text = "ScreenVoice · локальный помощник", Left=18, Top=16, Width=640, Height=32,
            Font = new Font("Segoe UI", 14, FontStyle.Bold) };
        state.SetBounds(20, 58, 640, 42);
        state.Text = "Первый запуск: загрузка модели ИИ и языковых данных потребует интернет.";
        var capture = new Button { Text = "Скриншот и ответ  (Ctrl + Alt + Q)", Left=20, Top=108, Width=630, Height=40 };
        capture.Click += async (_, _) => await CaptureAndAnswer();
        answer.SetBounds(20, 164, 630, 260);
        answer.Multiline = true; answer.ReadOnly = true; answer.ScrollBars = ScrollBars.Vertical;
        answer.Font = new Font("Segoe UI", 10);
        var note = new Label { Text = "Работа модели локальная после первой загрузки. Ctrl+Alt+Esc — выход. Обработка снимка начинается только по твоей команде.",
            Left=20, Top=438, Width=630, Height=40 };
        Controls.AddRange(new Control[] { title, state, capture, answer, note });
        voice.SetOutputToDefaultAudioDevice();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, HOTKEY_CAPTURE, MOD_CONTROL | MOD_ALT, Keys.Q);
        RegisterHotKey(Handle, HOTKEY_EXIT, MOD_CONTROL | MOD_ALT, Keys.Escape);
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, HOTKEY_CAPTURE); UnregisterHotKey(Handle, HOTKEY_EXIT);
        base.OnHandleDestroyed(e);
    }
    protected override void WndProc(ref Message m)
{
    bool capture = false;
    bool exit = false;

    if (m.Msg == WM_HOTKEY)
    {
        if (m.WParam.ToInt32() == HOTKEY_EXIT)
            exit = true;
        else if (m.WParam.ToInt32() == HOTKEY_CAPTURE)
            capture = true;
    }

    base.WndProc(ref m);

    if (exit)
        BeginInvoke(new Action(Close));
    else if (capture)
        BeginInvoke(new Action(async () => await CaptureAndAnswer()));
}

    async Task CaptureAndAnswer()
    {
        if (busy) return;
        busy = true; goEnabled(false);
        try
        {
            Directory.CreateDirectory(Root);
            string shot = Path.Combine(Root, "screen_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
            var bounds = SystemInformation.VirtualScreen;
            using (var bmp = new Bitmap(bounds.Width, bounds.Height))
            {
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
                bmp.Save(shot, System.Drawing.Imaging.ImageFormat.Png);
            }
            state.Text = "Подготовка локальной модели и распознавание текста…";
            await EnsureAssets();
            string extracted;
            using (var engine = new TesseractEngine(TessPath, "rus+eng", EngineMode.Default))
            using (var pix = Pix.LoadFromFile(shot))
            using (var page = engine.Process(pix))
                extracted = page.GetText();

            if (string.IsNullOrWhiteSpace(extracted))
                extracted = "На изображении не удалось распознать текст. Опиши возможное содержимое изображения по доступным данным.";
            state.Text = "ИИ формирует ответ на компьютере…";
            string result = await AskLocalModel(extracted);
            answer.Text = result;
            state.Text = "Готово. Ответ создан локально; снимок никуда не отправлялся.";
            voice.SpeakAsyncCancelAll();
            voice.SpeakAsync(result);
        }
        catch (Exception ex)
        {
            state.Text = "Не удалось выполнить запрос.";
            answer.Text = ex.ToString();
            MessageBox.Show(this, ex.Message, "ScreenVoice", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = false; goEnabled(true); }
    }

    void goEnabled(bool enabled)
    {
        foreach (Control c in Controls) if (c is Button) c.Enabled = enabled;
    }

    async Task EnsureAssets()
    {
        using var http = new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(30);
        if (!File.Exists(ModelPath))
        {
            state.Text = "Загрузка модели Qwen 3B (около 2 ГБ). Это только первый запуск…";
            var url = "https://huggingface.co/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/main/qwen2.5-3b-instruct-q4_k_m.gguf";
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync();
            await using var output = File.Create(ModelPath);
            await input.CopyToAsync(output);
        }
        Directory.CreateDirectory(TessPath);
        foreach (var lang in new[] { "eng", "rus" })
        {
            string target = Path.Combine(TessPath, lang + ".traineddata");
            if (File.Exists(target)) continue;
            state.Text = "Загрузка языкового пакета OCR: " + lang;
            var url = $"https://github.com/tesseract-ocr/tessdata_fast/raw/main/{lang}.traineddata";
            using var response = await http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            await File.WriteAllBytesAsync(target, await response.Content.ReadAsByteArrayAsync());
        }
    }

    async Task<string> AskLocalModel(string text)
    {
        var parameters = new ModelParams(ModelPath) { ContextSize = 2048, GpuLayerCount = 0 };
        using var weights = LLamaWeights.LoadFromFile(parameters);
        using var context = weights.CreateContext(parameters);
        var executor = new InteractiveExecutor(context);
        string prompt = "Ты полезный русскоязычный помощник. Отвечай кратко и точно. Если распознан текст задания, помоги его выполнить.\n\nРаспознанный текст со скриншота:\n" + text + "\n\nОтвет:";
        var output = new System.Text.StringBuilder();
        await foreach (var token in executor.InferAsync(prompt, new InferenceParams { MaxTokens = 350 }))
            output.Append(token);
        return output.ToString().Trim();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) voice.Dispose();
        base.Dispose(disposing);
    }
}
