using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PCL.Translation;
using Pcl.Ckan;

namespace PCL.SelfTest;

/// <summary>
///     启动器内置自测引擎：由环境变量 PCL_SELFTEST=&lt;分组&gt; 触发，按分组跑功能链路并写运行日志。
///     每个用例输出 `[SelfTest] PASS/FAIL/SKIP 名称 | 详情 | 耗时`，最后输出汇总行。
///     分组：translate（翻译）、instance（实例探测）、settings（设置读写）。
/// </summary>
public static class SelfTestRunner
{
    private static readonly StringBuilder Report = new();
    private static int _pass;
    private static int _fail;
    private static int _skip;

    public static async Task RunAsync(string groups)
    {
        var want = (groups ?? "").Trim().ToLowerInvariant();
        Report.Clear();
        _pass = _fail = _skip = 0;
        Write($"========== 自测开始 分组=[{want}] {DateTime.Now:HH:mm:ss} ==========");

        if (want is "all" or "translate" or "") await GroupTranslateAsync();
        if (want is "all" or "instance" or "") await GroupInstanceAsync();
        if (want is "all" or "settings" or "") await GroupSettingsAsync();
        if (want is "all" or "ckan") await GroupCkanAsync();
        if (want is "all" or "misc") await GroupMiscAsync();
        if (want is "all" or "log") await GroupLogAsync();
        if (want is "all" or "live")
        {
            // live 组会真实卸载/重装模组、启动 KSP、清空下载缓存，属破坏性用例：
            // 必须显式设置 PCL_SELFTEST_LIVE_CONFIRM=1 才执行，避免随手跑 all 就动了玩家的游戏目录。
            if (Environment.GetEnvironmentVariable("PCL_SELFTEST_LIVE_CONFIRM") == "1")
            {
                await GroupLiveAsync();
            }
            else
            {
                Write("SKIP live/group-confirm | 破坏性分组已跳过，需设置 PCL_SELFTEST_LIVE_CONFIRM=1 才执行");
                _skip++;
            }
        }

        Write($"========== 自测结束 PASS={_pass} FAIL={_fail} SKIP={_skip} {DateTime.Now:HH:mm:ss} ==========");
        Flush();
    }

    #region 用例执行框架

    /// <summary>单用例默认超时（秒）：到点直接判 FAIL，避免任一挂起点拖死整轮回归。可用 PCL_SELFTEST_TIMEOUT 覆盖。</summary>
    private static int CaseTimeoutSeconds
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("PCL_SELFTEST_TIMEOUT");
            return int.TryParse(raw, out var v) && v >= 5 ? v : 120;
        }
    }

    private static async Task CaseAsync(string name, Func<Task<string?>> body)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var work = Task.Run(body);
            var timeout = CaseTimeoutSeconds;
            var first = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(timeout))).ConfigureAwait(false);
            if (first != work)
            {
                _fail++;
                Write($"FAIL {name} | Timeout: {timeout}s 未返回（疑似阻塞，已跳过继续后续用例） | {sw.ElapsedMilliseconds}ms");
                return;
            }
            var detail = await work.ConfigureAwait(false);
            sw.Stop();
            _pass++;
            Write($"PASS {name} | {detail ?? "ok"} | {sw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _fail++;
            Write($"FAIL {name} | {ex.GetType().Name}: {ex.Message} | {sw.ElapsedMilliseconds}ms");
        }
    }

    private static Task CaseAsync(string name, Func<string?> body)
    {
        return CaseAsync(name, () => Task.FromResult(body()));
    }

    private static async Task CaseSkipAsync(string name, string reason)
    {
        _skip++;
        Write($"SKIP {name} | {reason}");
        await Task.CompletedTask;
    }

    private static void Write(string line)
    {
        Report.AppendLine(line);
        Common.Log("[SelfTest] " + line);
    }

    /// <summary>
    ///     自测产物（离屏渲染图等）的落盘目录：跟启动器自己的 PCL 目录放一起，不写进用户数据目录。
    /// </summary>
    private static string SelfTestArtifactDir()
    {
        return Path.Combine(Common.pathTemp, "SelfTest");
    }

    private static void Flush()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCL-KSP");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "selftest-last.log"), Report.ToString(), new UTF8Encoding(false));
        }
            catch (System.Exception innerEx)
            {
                PCL.Core.Logging.Swallowed.Report(innerEx);
            }
    }

    #endregion

    #region 对话框主题离屏校验辅助

    private static void WalkVisual(System.Windows.DependencyObject root, Action<System.Windows.DependencyObject> visit)
    {
        visit(root);
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            WalkVisual(System.Windows.Media.VisualTreeHelper.GetChild(root, i), visit);
        }
    }

    private static T? FindVisual<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        T? found = null;
        WalkVisual(root, node =>
        {
            if (found is null && node is T typed) found = typed;
        });
        return found;
    }

    private static System.Windows.Controls.TextBlock? FindTextBlock(System.Windows.DependencyObject root, string text)
    {
        System.Windows.Controls.TextBlock? found = null;
        WalkVisual(root, node =>
        {
            if (found is null && node is System.Windows.Controls.TextBlock tb && tb.Text == text) found = tb;
        });
        return found;
    }

    /// <summary>WCAG 相对亮度。</summary>
    private static double RelativeLuminance(System.Windows.Media.Color color)
    {
        static double Channel(byte value)
        {
            var s = value / 255d;
            return s <= 0.03928d ? s / 12.92d : Math.Pow((s + 0.055d) / 1.055d, 2.4d);
        }
        return 0.2126d * Channel(color.R) + 0.7152d * Channel(color.G) + 0.0722d * Channel(color.B);
    }

    /// <summary>WCAG 对比度（1 到 21）。</summary>
    private static double ContrastRatio(System.Windows.Media.Color a, System.Windows.Media.Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05d) / (lo + 0.05d);
    }

    #endregion

    #region 翻译

    private const string EnSample =
        "This mod adds a suite of science experiments and a new probe core for early-game exploration.";

    private static async Task GroupTranslateAsync()
    {
        Write("---------- 分组：翻译 ----------");
        var free = new FreeTranslationService();

        await CaseAsync("translate/free-en-zh", async () =>
        {
            var r = await free.TranslateAsync(EnSample, "zh-CN");
            if (string.IsNullOrWhiteSpace(r)) throw new InvalidOperationException("返回空译文");
            if (!HasCjk(r)) throw new InvalidOperationException("译文不含中文：" + r);
            return "→ " + r;
        });

        await CaseAsync("translate/free-zh-en", async () =>
        {
            var r = await free.TranslateAsync("这个模组增加了一套科学实验和一个新的探测核心。", "en");
            if (string.IsNullOrWhiteSpace(r)) throw new InvalidOperationException("返回空译文");
            if (HasCjk(r)) throw new InvalidOperationException("译文仍是中文：" + r);
            return "→ " + r;
        });

        await CaseAsync("translate/long-text-chunking", async () =>
        {
            var sb = new StringBuilder();
            for (var i = 1; i <= 12; i++)
                sb.Append($"Paragraph {i}: this mod adds science experiments, new parts and contracts for early game. ");
            var text = sb.ToString();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await free.TranslateAsync(text, "zh-CN");
            sw.Stop();
            if (string.IsNullOrWhiteSpace(r)) throw new InvalidOperationException("长文本返回空译文");
            if (!HasCjk(r)) throw new InvalidOperationException("长文本译文不含中文");
            return $"输入 {text.Length} 字符，输出 {r.Length} 字符，{sw.ElapsedMilliseconds}ms";
        });

        await CaseAsync("translate/factory-returns-free", () =>
        {
            var svc = TranslationServiceFactory.Create();
            if (svc is not FreeTranslationService)
                throw new InvalidOperationException("工厂未返回免费实现：" + svc.GetType().Name);
            return "类型 FreeTranslationService";
        });

    }

    private static bool HasCjk(string s)
    {
        foreach (var ch in s)
            if (ch >= '\u4e00' && ch <= '\u9fff')
                return true;
        return false;
    }

    #endregion

    #region 实例

    private static async Task GroupInstanceAsync()
    {
        Write("---------- 分组：实例 ----------");
        var probe = new KspInstanceService();
        var configured = KspSettings.Current.KspRootPath;

        await CaseAsync("instance/find-candidates", () =>
        {
            var roots = probe.FindCandidateRoots();
            var joined = string.Join("; ", roots);
            return Task.FromResult($"候选 {roots.Count} 个：{joined}");
        });

        await CaseAsync("instance/scan-drive-root-name-match", () =>
        {
            // 回归：盘符扫描曾经用 sub.StartsWith("Kerbal Space Program") 比较完整路径，永远匹配不到。
            var driveRoot = Path.GetPathRoot(configured);
            if (string.IsNullOrWhiteSpace(driveRoot))
                throw new InvalidOperationException("无法从已配置路径取盘符：" + configured);
            var scanned = probe.FindCandidatesUnder(driveRoot);
            var want = Path.GetFullPath(configured).TrimEnd('\\', '/');
            string? hit = null;
            foreach (var dir in scanned)
            {
                if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), want, StringComparison.OrdinalIgnoreCase))
                {
                    hit = dir;
                    break;
                }
            }
            if (hit is null)
                throw new InvalidOperationException(
                    $"盘符 {driveRoot} 扫描未命中已配置实例（返回 {scanned.Count} 个：{string.Join("; ", scanned)}）");
            return Task.FromResult($"盘符 {driveRoot} 扫描命中 {hit}");
        });

        await CaseAsync("instance/probe-configured-root", () =>
        {
            if (string.IsNullOrWhiteSpace(configured))
                throw new InvalidOperationException("设置里没有配置 KSP 根目录");
            var info = probe.Probe(configured);
            if (info is null) throw new InvalidOperationException("已配置的目录探测失败：" + configured);
            if (string.IsNullOrWhiteSpace(info.Version))
                throw new InvalidOperationException("探测到实例但版本为空");
            return Task.FromResult($"{info.RootPath} 版本={info.Version}");
        });

        await CaseAsync("instance/probe-non-ksp-returns-null", () =>
        {
            var info = probe.Probe(@"C:\Windows");
            if (info is not null) throw new InvalidOperationException("非 KSP 目录竟被识别为实例：" + info.RootPath);
            return Task.FromResult(@"C:\Windows 正确判定为非实例");
        });

        await CaseAsync("instance/buildid64-readable", () =>
        {
            var file = Path.Combine(configured, "buildID64.txt");
            if (!File.Exists(file)) throw new InvalidOperationException("buildID64.txt 不存在：" + file);
            var line = "";
            foreach (var l in File.ReadLines(file))
            {
                if (l.IndexOf("build id =", StringComparison.OrdinalIgnoreCase) >= 0) { line = l.Trim(); break; }
            }
            if (line.Length == 0) throw new InvalidOperationException("buildID64.txt 里没有 build id 行");
            return Task.FromResult(line);
        });

        await CaseAsync("instance/display-name-roundtrip", () =>
        {
            const string fake = @"X:\__selftest__\Kerbal Space Program";
            var before = KspSettings.GetDisplayName(fake);
            KspSettings.SetDisplayName(fake, "自测实例名");
            var renamed = KspSettings.GetDisplayName(fake);
            if (renamed != "自测实例名") throw new InvalidOperationException("改名未生效：" + renamed);
            KspSettings.SetDisplayName(fake, null);
            var restored = KspSettings.GetDisplayName(fake);
            if (restored != "Kerbal Space Program") throw new InvalidOperationException("恢复目录名失败：" + restored);
            return Task.FromResult($"首次={before}，改名={renamed}，复原={restored}");
        });
    }

    #endregion

    #region 设置

    private static async Task GroupSettingsAsync()
    {
        Write("---------- 分组：设置 ----------");

        await CaseAsync("settings/read-current", () =>
            Task.FromResult(
                $"KspRoot={KspSettings.Current.KspRootPath}；策略={KspSettings.Current.CkanRepoStrategy}；" +
                $"镜像={KspSettings.Current.CkanMirrorUrls.Count} 个；主页模式={KspSettings.Current.HomePageMode}"));

        await CaseAsync("settings/language-locked-zh-cn", () =>
            Task.FromResult(ProbeLanguageLock()));

        await CaseAsync("settings/save-and-parse-back", () =>
            Task.FromResult(ProbeSettingsFile()));
    }

    private static string ProbeSettingsFile()
    {
        KspSettings.Save();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PCL-KSP", "pclksp-settings.json");
        if (!File.Exists(path)) throw new InvalidOperationException("保存后文件不存在：" + path);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var savedRoot = root.TryGetProperty("KspRootPath", out var r) ? r.GetString() : null;
        if (savedRoot != KspSettings.Current.KspRootPath)
            throw new InvalidOperationException($"写盘内容与内存不一致：{savedRoot} ≠ {KspSettings.Current.KspRootPath}");
        var size = new FileInfo(path).Length;
        return $"已写盘 {size} 字节，KspRootPath 一致：{savedRoot}";
    }

    private static string ProbeLanguageLock()
    {
        var language = PCL.Core.App.Localization.LocalizationService.CurrentLanguage;
        if (!string.Equals(language.Code, "zh-CN", StringComparison.Ordinal))
            throw new InvalidOperationException("界面语言未锁定简体中文：" + language.Code);

        var format = PCL.Core.App.Localization.LocalizationService.CurrentFormatCulture;
        return $"CurrentLanguage={language.Code}，展示格式={format.Name}";
    }

    #endregion

    #region CKAN

    private static async Task GroupCkanAsync()
    {
        Write("---------- 分组：CKAN（只读） ----------");
        var svc = PCL.Launcher.Ckan;
        string sampleId = "";
        string secondId = "";

        await CaseAsync("ckan/attach-instance", () =>
        {
            if (svc is not ModService ms) throw new InvalidOperationException("服务类型不是 ModService");
            var inst = ms.CurrentInstance;
            if (inst is null) throw new InvalidOperationException("未附加任何 KSP 实例");
            return $"实例={inst.GameDir}，版本={inst.Version()}，名称={inst.Name}";
        });

        await CaseAsync("ckan/catalog-full-count", async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var all = await svc.SearchAsync(null);
            sw.Stop();
            if (all.Count < 500) throw new InvalidOperationException("目录条目过少：" + all.Count);
            var compatible = all.Count(m => m.IsCompatible);
            var tagged = all.Count(m => m.Tags is { Count: > 0 });
            var replaced = all.Count(m => !string.IsNullOrEmpty(m.ReplacedById));
            var installed = all.Count(m => m.IsInstalled);
            var cached = all.Count(m => m.IsCached);
            sampleId = (all.FirstOrDefault(m => m.IsCompatible && m.Tags is { Count: > 0 })?.Identifier)
                       ?? all[0].Identifier;
            secondId = all.FirstOrDefault(m => m.IsCompatible && m.Identifier != sampleId)?.Identifier ?? "";
            return $"共 {all.Count} 条（{sw.ElapsedMilliseconds}ms）；兼容 {compatible}；带标签 {tagged}；" +
                   $"被替换 {replaced}；已装 {installed}；已缓存 {cached}";
        });

        await CaseAsync("ckan/search-keyword", async () =>
        {
            var hit = await svc.SearchAsync("science");
            if (hit.Count == 0) throw new InvalidOperationException("搜索 science 无结果");
            return $"命中 {hit.Count} 条，首条={hit[0].Name}（{hit[0].Identifier}）";
        });

        await CaseAsync("ckan/search-case-insensitive", async () =>
        {
            var lower = await svc.SearchAsync("science");
            var upper = await svc.SearchAsync("SCIENCE");
            if (upper.Count != lower.Count)
                throw new InvalidOperationException($"大小写结果不一致：{lower.Count} vs {upper.Count}");
            return $"大小写均 {upper.Count} 条";
        });

        await CaseAsync("ckan/installed-list", async () =>
        {
            var list = await svc.ListInstalledAsync();
            var managed = list.Count(m => !m.IsAutodetected);
            var auto = list.Count(m => m.IsAutodetected);
            var names = string.Join(", ", list.Take(5).Select(m => m.Identifier));
            return $"已装 {list.Count} 个（CKAN 管理 {managed}，扫描识别 {auto}）；样例：{names}";
        });

        await CaseAsync("ckan/advanced-filter", async () =>
        {
            var all = await svc.SearchAsync(null);
            if (all.Count == 0) throw new InvalidOperationException("目录为空，无法验证高级检索");

            var byAuthor = PCL.ModAdvFilter.Apply(all,
                new PCL.ModSearchFilter("sarbian", null, null, null), _ => Array.Empty<string>());
            if (byAuthor.Count == 0) throw new InvalidOperationException("作者=sarbian 无命中");
            if (byAuthor.Any(m => m.Author?.IndexOf("sarbian", StringComparison.OrdinalIgnoreCase) < 0))
                throw new InvalidOperationException("作者过滤混入了不匹配项");
            if (byAuthor.Count >= all.Count) throw new InvalidOperationException("作者过滤没有缩小结果集");

            var byDesc = PCL.ModAdvFilter.Apply(all,
                new PCL.ModSearchFilter(null, "science", null, null), _ => Array.Empty<string>());
            if (byDesc.Count == 0) throw new InvalidOperationException("描述=science 无命中");
            if (byDesc.Any(m => m.Description?.IndexOf("science", StringComparison.OrdinalIgnoreCase) < 0))
                throw new InvalidOperationException("描述过滤混入了不匹配项");

            var byLicense = PCL.ModAdvFilter.Apply(all,
                new PCL.ModSearchFilter(null, null, "MIT", null), _ => Array.Empty<string>());
            if (byLicense.Count == 0) throw new InvalidOperationException("许可=MIT 无命中");

            var reverse = Launcher.Ckan.GetReverseAndConflicts("ModuleManager").Item1;
            var byDep = PCL.ModAdvFilter.Apply(all,
                new PCL.ModSearchFilter(null, null, null, "ModuleManager"), _ => reverse);
            if (byDep.Count == 0) throw new InvalidOperationException("依赖=ModuleManager 无命中（反向依赖表 " + reverse.Count + " 条）");
            if (byDep.Any(m => !reverse.Contains(m.Identifier, StringComparer.OrdinalIgnoreCase)
                && !reverse.Contains(m.Name, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException("依赖过滤混入了非依赖方");

            var combined = PCL.ModAdvFilter.Apply(all,
                new PCL.ModSearchFilter("sarbian", "science", null, null), _ => Array.Empty<string>());
            var empty = PCL.ModAdvFilter.Apply(all, new PCL.ModSearchFilter(null, null, null, null), _ => Array.Empty<string>());
            if (empty.Count != all.Count)
                throw new InvalidOperationException($"空条件应原样返回 {all.Count} 条，实际 {empty.Count} 条");

            return $"作者={byAuthor.Count} / 描述={byDesc.Count} / 许可={byLicense.Count} / 依赖={byDep.Count} / 组合={combined.Count} / 空条件={empty.Count}";
        });
        await CaseAsync("ckan/dialog-theme", () =>
        {
            var app = System.Windows.Application.Current
                      ?? throw new InvalidOperationException("Application 尚未创建，无法离屏渲染对话框");
            return app.Dispatcher.Invoke(() =>
            {
                const double scale = 1.5d;
                var window = PCL.CkanAdvancedSearchDialog.Build(null, _ => { });
                var content = window.Content as System.Windows.FrameworkElement
                              ?? throw new InvalidOperationException("对话框没有内容面板");
                content.Measure(new System.Windows.Size(window.Width, double.PositiveInfinity));
                content.Arrange(new System.Windows.Rect(0, 0, window.Width, content.DesiredSize.Height));
                content.UpdateLayout();

                if (window.WindowStyle != System.Windows.WindowStyle.None || !window.AllowsTransparency)
                {
                    throw new InvalidOperationException("对话框仍用系统标题栏，深色模式下会是白标题栏");
                }

                var border = FindVisual<System.Windows.Controls.Border>(content)
                             ?? throw new InvalidOperationException("外壳缺少 Border");
                var bg = border.Background as System.Windows.Media.SolidColorBrush;
                var wantBg = app.TryFindResource("ColorBrushBackground") as System.Windows.Media.SolidColorBrush;
                if (bg is null || wantBg is null) throw new InvalidOperationException("取不到外壳底色或主题 ColorBrushBackground");
                if (bg.Color != wantBg.Color)
                {
                    throw new InvalidOperationException($"外壳底色 {bg.Color} 未跟随主题 ColorBrushBackground {wantBg.Color}");
                }

                var title = FindTextBlock(content, "高级检索")
                            ?? throw new InvalidOperationException("标题栏缺少「高级检索」文字");
                var wantTitle = app.TryFindResource("ColorBrush2") as System.Windows.Media.SolidColorBrush;
                if (title.Foreground is not System.Windows.Media.SolidColorBrush titleBrush || wantTitle is null
                    || titleBrush.Color != wantTitle.Color)
                {
                    throw new InvalidOperationException("标题文字颜色未跟随主题 ColorBrush2");
                }

                var label = FindTextBlock(content, "作者")
                            ?? throw new InvalidOperationException("四个字段里找不到「作者」标签");
                var wantBody = app.TryFindResource("ColorBrush1") as System.Windows.Media.SolidColorBrush;
                if (label.Foreground is not System.Windows.Media.SolidColorBrush labelBrush || wantBody is null
                    || labelBrush.Color != wantBody.Color)
                {
                    throw new InvalidOperationException("正文颜色未跟随主题 ColorBrush1，主题切换后会退回白底浅字");
                }

                var closeButton = FindVisual<PCL.MyIconButton>(content)
                                  ?? throw new InvalidOperationException("标题栏缺少关闭按钮");
                var buttonCount = 0;
                WalkVisual(content, node =>
                {
                    if (node is PCL.MyButton) buttonCount++;
                });
                if (buttonCount < 3) throw new InvalidOperationException($"底部按钮数量异常：{buttonCount}");

                var contrastTitle = ContrastRatio(bg.Color, titleBrush.Color);
                var contrastBody = ContrastRatio(bg.Color, labelBrush.Color);
                if (contrastTitle < 4.5d || contrastBody < 4.5d)
                {
                    throw new InvalidOperationException($"对比度不足（标题 {contrastTitle:0.0}:1，正文 {contrastBody:0.0}:1，要求 ≥4.5:1）");
                }

                var dir = SelfTestArtifactDir();
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"dialog-theme-advanced-{DateTime.Now:HHmmss}.png");
                var w = (int)Math.Ceiling(content.ActualWidth * scale);
                var h = (int)Math.Ceiling(content.ActualHeight * scale);
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96d * scale, 96d * scale,
                    System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(content);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using (var fs = File.Create(path))
                {
                    encoder.Save(fs);
                }

                window.Close();
                return $"外壳无边框+主题底色 {bg.Color}；标题对比度 {contrastTitle:0.0}:1，正文 {contrastBody:0.0}:1；关闭按钮 {(closeButton.ToolTip as string ?? "?")}；底部按钮 {buttonCount} 个；渲染 {w}x{h} → {path}";
            });
        });

        await CaseAsync("ckan/title-translation", async () =>
        {
            var samples = new[] { "Module Manager", "Kerbal Engineer Redux", "Automated Science Sampler" };
            var (translated, failed) = await PCL.ModTitleTranslator.TranslateMissingAsync(samples);
            var prefixed = PCL.ModTitleTranslator.Prefix("Module Manager");
            if (translated == 0 && failed > 0)
                throw new InvalidOperationException($"标题翻译全部失败（{failed} 个），请检查免费翻译接口");
            if (!prefixed.EndsWith(" · Module Manager", StringComparison.Ordinal))
                throw new InvalidOperationException($"标题格式不对（英文原名应保留在中文后面）：{prefixed}");
            var chinese = PCL.ModTitleTranslator.TryGet("Module Manager");
            if (string.IsNullOrEmpty(chinese))
                throw new InvalidOperationException("译文没有进缓存");
            var cacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PCL-KSP", "mod-title-zh.json");
            if (!File.Exists(cacheFile)) throw new InvalidOperationException("译文缓存没有落盘");
            var again = await PCL.ModTitleTranslator.TranslateMissingAsync(samples);
            if (again.Translated != 0) throw new InvalidOperationException("第二次点击仍请求了接口，缓存没命中");

            // 卡片标题契约：主标题=中文，副标题=英文原名（中文在前、英文在后）。
            var project = new PCL.Comp.CompProject(new System.Text.Json.Nodes.JsonObject
            {
                ["DataSource"] = "CKAN",
                ["Type"] = (int)PCL.Comp.CompType.Mod,
                ["RawName"] = "Module Manager",
                ["Description"] = ""
            });
            project.DisplayTitleOverride = chinese;
            var cardTitle = project.GetControlTitle(true);
            if (cardTitle.Key != chinese || cardTitle.Value != "Module Manager")
                throw new InvalidOperationException($"卡片标题契约不对：主「{cardTitle.Key}」副「{cardTitle.Value}」");

            // 离屏渲染真实卡片（铺主题底色），确认中文主标题在左、英文原名以灰色小字紧随其后，不被裁掉。
            var app = System.Windows.Application.Current
                      ?? throw new InvalidOperationException("Application 尚未创建，无法离屏渲染模组卡片");
            var renderInfo = app.Dispatcher.Invoke(() =>
            {
                var item = new PCL.MyCompItem { Title = chinese, SubTitle = "Module Manager" };
                item.Description = "Allows you to manage all your mods in one place.";
                var host = new System.Windows.Controls.Border
                {
                    Background = app.TryFindResource("ColorBrushBackground") as System.Windows.Media.Brush
                                 ?? System.Windows.Media.Brushes.Black,
                    Padding = new System.Windows.Thickness(8),
                    Child = item
                };
                host.Measure(new System.Windows.Size(720d, double.PositiveInfinity));
                host.Arrange(new System.Windows.Rect(0, 0, 720d, host.DesiredSize.Height));
                host.UpdateLayout();

                if (item.LabTitle.Text != chinese)
                    throw new InvalidOperationException($"卡片主标题没显示中文：{item.LabTitle.Text}");
                if (item.LabTitleRaw.Text != "Module Manager")
                    throw new InvalidOperationException($"卡片副标题没保留英文原名：{item.LabTitleRaw.Text}");
                if (item.LabTitleRaw.Visibility != System.Windows.Visibility.Visible)
                    throw new InvalidOperationException("卡片副标题被折叠，英文原名不可见");
                var pTitle = item.LabTitle.TransformToAncestor(item).Transform(new System.Windows.Point(0, 0));
                var pRaw = item.LabTitleRaw.TransformToAncestor(item).Transform(new System.Windows.Point(0, 0));
                if (pRaw.X >= 720d)
                    throw new InvalidOperationException($"英文原名被挤出可视区（X={pRaw.X:0.0}）");
                var titleRight = pTitle.X + item.LabTitle.ActualWidth;
                if (pRaw.X <= titleRight - 2d)
                    throw new InvalidOperationException($"英文原名没有排在中文右侧（中文右边界 {titleRight:0.0}，英文起点 {pRaw.X:0.0}）");

                const double scale = 1.5d;
                var w = (int)Math.Ceiling(host.ActualWidth * scale);
                var h = (int)Math.Ceiling(host.ActualHeight * scale);
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96d * scale, 96d * scale,
                    System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(host);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                var dir = SelfTestArtifactDir();
                Directory.CreateDirectory(dir);
                var png = Path.Combine(dir, $"mod-title-card-{DateTime.Now:HHmmss}.png");
                using (var fs = File.Create(png))
                {
                    encoder.Save(fs);
                }

                return $"卡片「{item.LabTitle.Text}」在左、「{item.LabTitleRaw.Text}」在右（间距 {pRaw.X - titleRight:0.0}px）；渲染 {w}x{h} → {png}";
            });

            return $"新增译文 {translated} 个（失败 {failed}）；示例「{prefixed}」；再次点击为缓存命中；卡片主/副标题={cardTitle.Key}/{cardTitle.Value}；{renderInfo}";
        });

        await CaseAsync("ckan/versions", async () =>
        {
            if (sampleId.Length == 0) throw new InvalidOperationException("没有取到样例模组标识");
            var vs = await svc.GetVersionsAsync(sampleId);
            if (vs.Count == 0) throw new InvalidOperationException($"{sampleId} 无版本列表");
            var compat = vs.Count(v => v.IsCompatible);
            return $"{sampleId} 共 {vs.Count} 个版本（兼容 {compat}），最新={vs[0].Version}";
        });

        await CaseAsync("ckan/install-plan", async () =>
        {
            if (sampleId.Length == 0) throw new InvalidOperationException("没有取到样例模组标识");
            var plan = await svc.GetInstallPlanAsync(sampleId);
            if (plan is null) throw new InvalidOperationException("解析器返回 null（实例无注册表或标识未知）");
            if (plan.FailureReason is not null)
                throw new InvalidOperationException("解析失败：" + plan.FailureReason);
            if (plan.ProviderChoices is { Count: > 0 })
                return $"需选提供者 {plan.ProviderChoices.Count} 个（{plan.ProviderChoices[0].Requested}）";
            return $"{sampleId} → 安装 {plan.ToInstall.Count}、升级 {plan.ToUpgrade.Count}、移除 {plan.ToRemove.Count}";
        });

        await CaseAsync("ckan/plan-with-recommendations", async () =>
        {
            var plain = await svc.GetInstallPlanAsync(sampleId, false, null, false);
            var withRec = await svc.GetInstallPlanAsync(sampleId, false, null, true);
            if (plain is null || withRec is null) throw new InvalidOperationException("计划为空");
            return $"普通={plain.ToInstall.Count} 项；含推荐={withRec.ToInstall.Count} 项" +
                   (withRec.ToInstall.Count >= plain.ToInstall.Count ? "（推荐未减少项数）" : "（推荐反而减少，异常）");
        });

        await CaseAsync("ckan/contents", async () =>
        {
            var c = await svc.GetContentsAsync(sampleId);
            return $"{sampleId} 内容条目 {c.Count} 个" +
                   (c.Count > 0 ? "，首条=" + c[0].Path : "（未缓存安装包，退回元数据描述符为空）");
        });

        await CaseAsync("ckan/cache-stats", async () =>
        {
            var stats = await svc.GetCacheStatsAsync();
            if (stats is null) throw new InvalidOperationException("缓存统计返回 null");
            return $"{stats.FileCount} 个文件，{stats.TotalBytes / 1024} KB，目录={stats.CachePath}";
        });

        await CaseAsync("ckan/is-cached", () =>
        {
            var cached = svc.IsCached(sampleId);
            return $"{sampleId} 缓存命中={cached}";
        });

        await CaseAsync("ckan/orphan-dependencies", async () =>
        {
            var orphans = await svc.GetOrphanDependenciesAsync();
            return $"可清理孤儿依赖 {orphans.Count} 个" +
                   (orphans.Count > 0 ? "：" + string.Join(", ", orphans.Take(5).Select(o => o.Identifier)) : "");
        });

        await CaseAsync("ckan/conflict-pairs", async () =>
        {
            var pairs = await svc.GetConflictPairsAsync();
            return $"已装模组内部冲突 {pairs.Count} 对" +
                   (pairs.Count > 0 ? "：" + pairs[0].Name + " ↔ " + pairs[0].ConflictsWithName : "");
        });

        await CaseAsync("ckan/audit-recommendations", async () =>
        {
            var rec = await svc.GetAuditRecommendationsAsync();
            return $"推荐未装 {rec.Count} 条" +
                   (rec.Count > 0 ? "：" + string.Join(", ", rec.Take(4).Select(r => r.Name)) : "");
        });

        await CaseAsync("ckan/optional-relations", async () =>
        {
            var rel = await svc.GetOptionalRelationsAsync(sampleId);
            if (rel is null) throw new InvalidOperationException($"{sampleId} 关系读取返回 null");
            return $"recommends {rel.Recommends.Count} 个，suggests {rel.Suggests.Count} 个";
        });

        await CaseAsync("ckan/reverse-deps-and-conflicts", () =>
        {
            var (rev, conf) = svc.GetReverseAndConflicts(sampleId);
            return $"依赖它的已装模组 {rev.Count} 个，与它冲突 {conf.Count} 个";
        });

        await CaseAsync("ckan/unmanaged-list", async () =>
        {
            var list = await svc.GetUnmanagedAsync();
            return $"扫描登记未托管项 {list.Count} 个" +
                   (list.Count > 0 ? "：" + string.Join(", ", list.Take(5).Select(u => u.Identifier)) : "");
        });

        await CaseAsync("ckan/multi-install-plan", async () =>
        {
            if (secondId.Length == 0) throw new InvalidOperationException("没有第二个样例标识");
            var plan = await svc.GetMultiInstallPlanAsync(new[] { sampleId, secondId });
            if (plan is null) throw new InvalidOperationException("批量解析返回 null");
            if (plan.FailureReason is not null)
                throw new InvalidOperationException("批量解析失败：" + plan.FailureReason);
            return $"批量 {sampleId}+{secondId} → 安装 {plan.ToInstall.Count}、升级 {plan.ToUpgrade.Count}、移除 {plan.ToRemove.Count}";
        });

        await CaseAsync("ckan/download-bridge-config-sync", () =>
        {
            var oldEnabled = CKAN.NetAsyncDownloader.GitHubAccelerationEnabled;
            var oldPrefix = CKAN.NetAsyncDownloader.GitHubAccelerationPrefix;
            try
            {
                using var ms = new ModService();
                ms.GitHubAccelerationEnabled = true;
                ms.GitHubAccelerationPrefix = "https://demo.invalid/";
                if (!CKAN.NetAsyncDownloader.GitHubAccelerationEnabled)
                    throw new InvalidOperationException("ModService.GitHubAccelerationEnabled 未同步到下载桥接层");
                if (CKAN.NetAsyncDownloader.GitHubAccelerationPrefix != "https://demo.invalid/")
                    throw new InvalidOperationException("ModService.GitHubAccelerationPrefix 未同步到下载桥接层：" + CKAN.NetAsyncDownloader.GitHubAccelerationPrefix);
                return "属性写入即同步到 NetAsyncDownloader 静态桥接配置";
            }
            finally
            {
                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = oldEnabled;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = oldPrefix;
            }
        });

        await CaseAsync("ckan/download-bridge-accel", async () =>
        {
            // 本地假加速前缀服务：确认 NetAsyncDownloader 走的确实是 PCL 下载器，且 github.com 地址先套加速前缀。
            var body = System.Text.Encoding.UTF8.GetBytes("pcl-download-bridge-ok\n");
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var serverCts = new System.Threading.CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                try
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        using var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                        using var stream = client.GetStream();
                        var sb = new System.Text.StringBuilder();
                        var buf = new byte[4096];
                        while (!sb.ToString().Contains("\r\n\r\n"))
                        {
                            var n = await stream.ReadAsync(buf, 0, buf.Length, serverCts.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            sb.Append(System.Text.Encoding.ASCII.GetString(buf, 0, n));
                        }
                        requests.Enqueue(sb.ToString().Split('\n')[0].Trim());
                        var header = System.Text.Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(header, 0, header.Length, serverCts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(body, 0, body.Length, serverCts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (System.Net.Sockets.SocketException) { }
            });

            var oldEnabled = CKAN.NetAsyncDownloader.GitHubAccelerationEnabled;
            var oldPrefix = CKAN.NetAsyncDownloader.GitHubAccelerationPrefix;
            var tmp = Path.Combine(Path.GetTempPath(), $"pcl-bridge-{Guid.NewGuid():N}.bin");
            try
            {
                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = true;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = $"http://127.0.0.1:{port}/";
                var url = new Uri("https://github.com/pcl-ksp-selftest/no-such-repo/raw/main/probe.bin");
                var target = new CKAN.NetAsyncDownloader.DownloadTargetFile(url, tmp, 0);
                var dl = new CKAN.NetAsyncDownloader(new CKAN.NullUser(),
                    () => System.Security.Cryptography.SHA256.Create(), "Pcl.Ckan.SelfTest");
                var progressEvents = 0;
                CKAN.NetAsyncDownloader.DownloadTarget? doneTarget = null;
                Exception? doneError = null;
                string? doneEtag = "unset";
                string doneHash = "";
                dl.TargetProgress += (t, left, total) => System.Threading.Interlocked.Increment(ref progressEvents);
                dl.onOneCompleted += (t, err, etag, hash) =>
                {
                    doneTarget = t;
                    doneError = err;
                    doneEtag = etag;
                    doneHash = hash;
                };
                dl.DownloadAndWait(new[] { target });

                if (!File.Exists(tmp)) throw new InvalidOperationException("下载文件不存在：" + tmp);
                var actual = File.ReadAllBytes(tmp);
                if (!actual.AsSpan().SequenceEqual(body))
                    throw new InvalidOperationException($"下载内容不一致（{actual.Length} 字节）");
                var expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
                if (!string.Equals(doneHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"SHA256 不一致：{doneHash} ≠ {expectedHash}");
                if (doneError != null) throw new InvalidOperationException("onOneCompleted 带错：" + doneError.Message);
                if (doneTarget != target) throw new InvalidOperationException("onOneCompleted 的 target 不对");
                if (progressEvents == 0) throw new InvalidOperationException("TargetProgress 没有触发");
                if (target.size != body.Length) throw new InvalidOperationException($"target.size 未回调 CalculateSize：{target.size} ≠ {body.Length}");
                if (!requests.Any(r => r.Contains("github.com/pcl-ksp-selftest/no-such-repo", StringComparison.Ordinal)))
                    throw new InvalidOperationException("加速前缀未生效，本地服务收到的请求：" + string.Join(" | ", requests));
                return $"本地前缀收到 {requests.Count} 个请求（首条={requests.FirstOrDefault()}）；内容 {body.Length} 字节；SHA256 一致；etag={(doneEtag == null ? "null" : doneEtag)}；进度事件 {progressEvents} 次";
            }
            finally
            {
                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = oldEnabled;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = oldPrefix;
                serverCts.Cancel();
                try { listener.Stop(); } catch { }
                try { await serverTask.ConfigureAwait(false); } catch { }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        });

        await CaseAsync("ckan/download-bridge-fallback", () =>
        {
            // 确定性验证回退链：github.com 的 https 地址生成 [加速前缀+原地址, 原地址]，
            // 前缀不可用时 PCL FileDownloader 会按列表顺序尝试下一个地址（原地址）。
            var buildUrlList = typeof(CKAN.NetAsyncDownloader).GetMethod("BuildUrlList",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (buildUrlList == null) throw new InvalidOperationException("找不到 NetAsyncDownloader.BuildUrlList");
            var oldEnabled = CKAN.NetAsyncDownloader.GitHubAccelerationEnabled;
            var oldPrefix = CKAN.NetAsyncDownloader.GitHubAccelerationPrefix;
            try
            {
                var gh = new Uri("https://github.com/KSP-CKAN/CKAN-meta/archive/master.tar.gz");
                var other = new Uri("https://example.invalid/mod.zip");

                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = true;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = "https://ghfast.top";
                var list = (List<string>)buildUrlList.Invoke(null, new object[] { new List<Uri> { gh, other } })!;
                var expected = new List<string>
                {
                    "https://ghfast.top/https://github.com/KSP-CKAN/CKAN-meta/archive/master.tar.gz",
                    "https://github.com/KSP-CKAN/CKAN-meta/archive/master.tar.gz",
                    "https://example.invalid/mod.zip"
                };
                if (!list.SequenceEqual(expected))
                    throw new InvalidOperationException("加速 URL 列表不对：" + string.Join(" | ", list));

                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = false;
                list = (List<string>)buildUrlList.Invoke(null, new object[] { new List<Uri> { gh } })!;
                if (list.Count != 1 || list[0] != gh.AbsoluteUri)
                    throw new InvalidOperationException("关闭加速后不应改写地址：" + string.Join(" | ", list));

                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = true;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = "https://ghfast.top/?x=1";
                list = (List<string>)buildUrlList.Invoke(null, new object[] { new List<Uri> { gh } })!;
                if (list.Count != 1 || list[0] != gh.AbsoluteUri)
                    throw new InvalidOperationException("非法前缀应被忽略：" + string.Join(" | ", list));

                return "github.com 地址优先走加速前缀、原地址保留回退；关闭加速/非法前缀时不改写";
            }
            finally
            {
                CKAN.NetAsyncDownloader.GitHubAccelerationEnabled = oldEnabled;
                CKAN.NetAsyncDownloader.GitHubAccelerationPrefix = oldPrefix;
            }
        });

        await CaseAsync("ckan/download-bridge-parallel", async () =>
        {
            // 本地假服务：每个连接先等 400ms 再回应，统计最大同时在处理的请求数，验证多个 target 并行下载。
            var delayMs = 400;
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var active = 0;
            var maxActive = 0;
            var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var serverCts = new System.Threading.CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                try
                {
                    while (!serverCts.IsCancellationRequested)
                    {
                        var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                        _ = Task.Run(async () =>
                        {
                            var current = System.Threading.Interlocked.Increment(ref active);
                            while (true)
                            {
                                var m = System.Threading.Volatile.Read(ref maxActive);
                                if (current <= m || System.Threading.Interlocked.CompareExchange(ref maxActive, current, m) == m) break;
                            }
                            try
                            {
                                using (client)
                                using (var stream = client.GetStream())
                                {
                                    var sb = new System.Text.StringBuilder();
                                    var buf = new byte[4096];
                                    while (!sb.ToString().Contains("\r\n\r\n"))
                                    {
                                        var n = await stream.ReadAsync(buf, 0, buf.Length, serverCts.Token).ConfigureAwait(false);
                                        if (n <= 0) break;
                                        sb.Append(System.Text.Encoding.ASCII.GetString(buf, 0, n));
                                    }
                                    var firstLine = sb.ToString().Split('\n')[0].Trim();
                                    requests.Enqueue(firstLine);
                                    var parts = firstLine.Split(' ');
                                    var path = parts.Length > 1 ? parts[1] : "/";
                                    await Task.Delay(delayMs, serverCts.Token).ConfigureAwait(false);
                                    var body = System.Text.Encoding.UTF8.GetBytes("parallel-ok:" + path);
                                    var header = System.Text.Encoding.ASCII.GetBytes(
                                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                                    await stream.WriteAsync(header, 0, header.Length, serverCts.Token).ConfigureAwait(false);
                                    await stream.WriteAsync(body, 0, body.Length, serverCts.Token).ConfigureAwait(false);
                                    await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                }
                            }
                            catch { }
                            finally { System.Threading.Interlocked.Decrement(ref active); }
                        });
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (System.Net.Sockets.SocketException) { }
            });

            var tmpFiles = new List<string>();
            try
            {
                var targets = new List<CKAN.NetAsyncDownloader.DownloadTarget>();
                for (var i = 0; i < 3; i++)
                {
                    var tmp = Path.Combine(Path.GetTempPath(), $"pcl-bridge-par-{Guid.NewGuid():N}.bin");
                    tmpFiles.Add(tmp);
                    targets.Add(new CKAN.NetAsyncDownloader.DownloadTargetFile(
                        new Uri($"http://127.0.0.1:{port}/p{i}.bin"), tmp, 0));
                }
                var dl = new CKAN.NetAsyncDownloader(new CKAN.NullUser(),
                    () => System.Security.Cryptography.SHA256.Create(), "Pcl.Ckan.SelfTest");
                var completed = 0;
                var completedErrors = new List<Exception>();
                var doneLock = new object();
                dl.onOneCompleted += (t, err, etag, hash) =>
                {
                    lock (doneLock)
                    {
                        if (err != null) completedErrors.Add(err);
                        completed++;
                    }
                };

                var sw = System.Diagnostics.Stopwatch.StartNew();
                dl.DownloadAndWait(targets);
                sw.Stop();

                if (completed != targets.Count)
                    throw new InvalidOperationException($"onOneCompleted 次数 {completed} ≠ {targets.Count}");
                if (completedErrors.Count > 0)
                    throw new InvalidOperationException("下载出错：" + completedErrors[0].Message);
                for (var i = 0; i < targets.Count; i++)
                {
                    var actual = File.ReadAllText(tmpFiles[i]);
                    var expect = "parallel-ok:/p" + i + ".bin";
                    if (actual != expect)
                        throw new InvalidOperationException($"第 {i} 个文件内容不对：{actual}");
                }
                if (maxActive < 2)
                    throw new InvalidOperationException($"未检测到并行下载：最大同时连接数={maxActive}，耗时 {sw.ElapsedMilliseconds}ms，请求={string.Join(" | ", requests)}");
                return $"3 个目标并行下载：最大同时连接 {maxActive}，请求 {requests.Count} 次，耗时 {sw.ElapsedMilliseconds}ms";
            }
            finally
            {
                serverCts.Cancel();
                try { listener.Stop(); } catch { }
                try { await serverTask.ConfigureAwait(false); } catch { }
                foreach (var f in tmpFiles)
                {
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
                }
            }
        });
        await CaseSkipAsync("ckan/scan-unmanaged", "会写注册表（非只读），本轮不执行，避免改动你的实例状态");
    }

    #endregion

    #region 其他（收藏 / 图标回填 / 主页预设）

    private static async Task GroupMiscAsync()
    {
        Write("---------- 分组：收藏 / 图标回填 / 主页 ----------");
        var svc = PCL.Launcher.Ckan;

        await CaseAsync("favorites/list-and-lookup", () =>
        {
            var list = Comp.CompFavorites.FavoritesList;
            if (list is null) throw new InvalidOperationException("收藏夹列表为 null");
            var total = list.Sum(f => f.Favs.Count);
            if (total > 0)
            {
                var sample = list.SelectMany(f => f.Favs).First();
                if (!Comp.CompFavorites.IsFavourite(sample))
                    throw new InvalidOperationException("收藏夹里的 ID 反查失败：" + sample);
                return $"{list.Count} 个收藏夹，共 {total} 项，抽样命中 {sample}";
            }
            return $"{list.Count} 个收藏夹，共 0 项（尚无收藏）";
        });

        await CaseAsync("favorites/share-code-roundtrip", () =>
        {
            var ids = new System.Collections.Generic.HashSet<string> { "A-mod", "B-mod", "C-mod" };
            var code = Comp.CompFavorites.GetShareCode(ids);
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("分享码为空");
            var back = Comp.CompFavorites.GetIdsByShareCode(code);
            if (back.Count != ids.Count)
                throw new InvalidOperationException($"分享码往返丢失：{ids.Count} → {back.Count}");
            return $"分享码 {code.Length} 字符，往返 {back.Count} 项一致";
        });

        await CaseAsync("spacedock/enrich-range", async () =>
        {
            var all = await svc.SearchAsync(null);
            var list = all.Take(5).ToList();
            await svc.EnrichRangeAsync(list, 0, list.Count);
            var withIcon = list.Count(m => !string.IsNullOrWhiteSpace(m.IconUrl));
            var withDownloads = list.Count(m => m.Downloads > 0);
            var withAuthor = list.Count(m => !string.IsNullOrWhiteSpace(m.Author));
            if (withIcon + withDownloads == 0)
                throw new InvalidOperationException("5 条样例全部未回填到图标/下载量（SpaceDock 可能不可达）");
            return $"5 条中：图标 {withIcon}、下载量 {withDownloads}、作者 {withAuthor}；样例={list[0].Name}";
        });

        await CaseAsync("misc/modlist-export", () =>
        {
            var rows = new[]
            {
                new Pcl.Ckan.ModSearchResult(Identifier: "AlphaMod", Name: "Alpha Mod", Description: null,
                    Author: "Author,With,Comma", License: "MIT", Version: "1.2.0", Homepage: null,
                    IsInstalled: true, HasUpdate: false),
                new Pcl.Ckan.ModSearchResult(Identifier: "BetaMod", Name: "Beta \"Quoted\" Mod", Description: null,
                    Author: "Plain", License: "GPL-3.0", Version: "0.9", Homepage: null,
                    IsInstalled: true, HasUpdate: false),
                new Pcl.Ckan.ModSearchResult(Identifier: "GammaMod", Name: "Gamma Mod", Description: null,
                    Author: null, License: null, Version: "2.0", Homepage: null,
                    IsInstalled: true, HasUpdate: false)
            };

            var txt = PCL.ModListExport.BuildText(rows);
            var csv = PCL.ModListExport.BuildCsv(rows);
            if (!txt.StartsWith("Alpha Mod | 1.2.0 |", StringComparison.Ordinal))
                throw new InvalidOperationException("TXT 未按名称排序：" + txt.Split('\n')[0]);
            if (!csv.StartsWith(PCL.ModListExport.CsvHeader, StringComparison.Ordinal))
                throw new InvalidOperationException("CSV 缺表头");
            if (!csv.Contains("\"Author,With,Comma\""))
                throw new InvalidOperationException("CSV 未转义含逗号字段");
            if (!csv.Contains("\"Beta \"\"Quoted\"\" Mod\""))
                throw new InvalidOperationException("CSV 未转义引号字段");
            if (!txt.Contains("Author,With,Comma") || txt.Contains("\"Author,With,Comma\""))
                throw new InvalidOperationException("TXT 未按原文输出含逗号字段（不应做 CSV 转义）");
            if (txt.Split('\n').Length != 3 || csv.Split('\n').Length != 4)
                throw new InvalidOperationException($"行数不符：TXT {txt.Split('\n').Length} / CSV {csv.Split('\n').Length}");

            var dir = Path.Combine(Path.GetTempPath(), "pcl-export-selftest");
            Directory.CreateDirectory(dir);
            var txtPath = Path.Combine(dir, "list.txt");
            var csvPath = Path.Combine(dir, "list.csv");
            File.WriteAllText(txtPath, txt, new System.Text.UTF8Encoding(true));
            File.WriteAllText(csvPath, csv, new System.Text.UTF8Encoding(true));
            var backTxt = File.ReadAllText(txtPath, System.Text.Encoding.UTF8);
            var backCsv = File.ReadAllText(csvPath, System.Text.Encoding.UTF8);
            if (!backTxt.Equals(txt, StringComparison.Ordinal) || !backCsv.Equals(csv, StringComparison.Ordinal))
                throw new InvalidOperationException("落盘后读回内容不一致");
            Directory.Delete(dir, true);
            return $"TXT {txt.Length} 字符 / CSV {csv.Length} 字符，转义与排序均正确";
        });
        await CaseAsync("homepage/preset-list", () =>
        {
            var all = HomePagePreset.All;
            if (all.Length == 0) throw new InvalidOperationException("主页预设列表为空");
            var titles = string.Join(" / ", all.Select(p => p.Id + ":" + p.Title));
            var resolved = HomePagePreset.Resolve(999) == 0 ? "999→0（回退内置）" : "Resolve 异常";
            return $"{all.Length} 个预设：{titles}；{resolved}";
        });

        await CaseAsync("homepage/mode-value", () =>
        {
            var mode = KspSettings.Current.HomePageMode;
            if (mode is < 0 or > 3) throw new InvalidOperationException("主页模式越界：" + mode);
            var preset = KspSettings.Current.HomePagePreset;
            if (HomePagePreset.Find(preset) is null) throw new InvalidOperationException("预设编号不存在：" + preset);
            return $"模式={mode}，预设={preset}（{HomePagePreset.Find(preset)!.Title}）";
        });

        await CaseAsync("wiki/clean-markup", () =>
        {
            const string html = "<p>天体的 [[atmosphere|大气]] 会让穿过它的物体减速，"
                                + "参见 [[Kerbin]] 与 [https://wiki.kerbalspaceprogram.com/wiki/Duna Duna]，"
                                + "另有残留 [atmosphere|大气] 与 [[File:Rock.png]] 图片。</p>";
            var text = PCL.Pages.PageHome.CleanWikiText(html, "大气");
            if (text.Contains("[[") || text.Contains("]]"))
                throw new InvalidOperationException("正文仍残留双方括号：" + text);
            if (text.Contains("|"))
                throw new InvalidOperationException("正文仍残留竖线：" + text);
            if (text.Contains("https://"))
                throw new InvalidOperationException("正文仍残留裸链接：" + text);
            if (!text.Contains("大气") || !text.Contains("Kerbin") || !text.Contains("Duna"))
                throw new InvalidOperationException("链接文字被吞掉：" + text);
            return "清洗结果：" + text;
        });

        await CaseAsync("settings/ckan-datadir-migrated", () =>
        {
            var dir = KspSettings.Current.CkanDataDir ?? "";
            var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PKL", "Ckan");
            if (dir.TrimEnd('\\', '/').Equals(legacy.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("CKAN 数据目录仍是旧路径：" + dir);
            return $"CKAN 数据目录={dir}（已不在旧 PKL 目录下）";
        });
    }

    #region 日志

    private static async Task GroupLogAsync()
    {
        Write("---------- 分组：日志 ----------");

        await CaseAsync("log/swallow-throttle", () =>
        {
            var beforeMerged = PCL.Core.Logging.Swallowed.MergedTotal;
            var beforeSites = PCL.Core.Logging.Swallowed.SiteCount;
            for (var i = 0; i < 3; i++)
                PCL.Core.Logging.Swallowed.Report(new InvalidOperationException("selftest-swallow-" + i));
            var merged = PCL.Core.Logging.Swallowed.MergedTotal - beforeMerged;
            var sites = PCL.Core.Logging.Swallowed.SiteCount - beforeSites;
            if (merged != 2) throw new InvalidOperationException($"同站点 3 次本应合并 2 次，实际合并 {merged} 次");
            if (sites != 1) throw new InvalidOperationException($"本应只新增 1 个调用点，实际 {sites} 个");
            return $"同站点 3 次 → 落盘 1 条、合并 {merged} 次、调用点 +{sites}";
        });

        await CaseAsync("log/swallow-window", () =>
        {
            var window = PCL.Core.Logging.Swallowed.QuietWindow;
            var maxSites = PCL.Core.Logging.Swallowed.MaxSites;
            if (window <= TimeSpan.Zero) throw new InvalidOperationException("限流窗口未生效：" + window);
            if (maxSites <= 0) throw new InvalidOperationException("调用点上限异常：" + maxSites);
            return $"窗口={window.TotalSeconds:0}s，调用点上限={maxSites}";
        });
    }

    #endregion
    #endregion

    #region 实例实改（破坏性，用户已授权）

    private sealed class LogProgress : IProgress<string>
    {
        public void Report(string value) => Common.Log("[SelfTest]   进度 " + value);
    }

    private static async Task GroupLiveAsync()
    {
        Write("---------- 分组：实例实改（会改 D:\\Kerbal Space Program） ----------");
        var svc = PCL.Launcher.Ckan;
        string target = "";
        string beforeVersion = "";

        await CaseAsync("live/scan-unmanaged", async () =>
        {
            var before = (await svc.GetUnmanagedAsync()).Count;
            var changed = await svc.ScanUnmanagedAsync();
            var after = (await svc.GetUnmanagedAsync()).Count;
            return $"扫描前登记 {before} 个，本次有变化={changed}，扫描后 {after} 个";
        });

        await CaseAsync("live/choose-safe-target", async () =>
        {
            var installed = (await svc.ListInstalledAsync()).Where(m => !m.IsAutodetected).ToList();
            Common.Log($"[SelfTest]    已装管理项 {installed.Count} 个，逐个评估可安全往返的目标");
            var rejected = new List<string>();
            foreach (var m in installed)
            {
                if (string.IsNullOrWhiteSpace(m.Identifier))
                {
                    rejected.Add("(空标识)");
                    continue;
                }
                var (rev, _) = svc.GetReverseAndConflicts(m.Identifier);
                if (rev.Count > 0)
                {
                    rejected.Add($"{m.Identifier}:被{rev.Count}个依赖");
                    continue;
                }
                var plan = await svc.GetInstallPlanAsync(m.Identifier);
                if (plan is null)
                {
                    rejected.Add($"{m.Identifier}:拿不到计划");
                    continue;
                }
                if (plan.FailureReason is not null)
                {
                    rejected.Add($"{m.Identifier}:{plan.FailureReason}");
                    continue;
                }
                if (plan.ToRemove.Count > 0)
                {
                    rejected.Add($"{m.Identifier}:会先移除{plan.ToRemove.Count}项");
                    continue;
                }
                if (plan.ToInstall.Count > 3)
                {
                    rejected.Add($"{m.Identifier}:要装{plan.ToInstall.Count}项");
                    continue;
                }
                target = m.Identifier;
                beforeVersion = m.Version ?? "";
                return $"{target}（{beforeVersion}）反向依赖 0、计划 装{plan.ToInstall.Count}/移除 0，适合往返";
            }
            Common.Log("[SelfTest]    被排除的候选：" + string.Join("; ", rejected.Take(30)));
            throw new InvalidOperationException($"没有可安全往返的目标（共评估 {installed.Count} 项，排除原因已写入日志）");
        });

        await CaseAsync("live/uninstall-then-reinstall", async () =>
        {
            if (target.Length == 0) throw new InvalidOperationException("没有选定目标");
            Common.Log($"[SelfTest]    准备卸载 {target}（版本 {beforeVersion}）");
            await svc.UninstallAsync(target, new LogProgress());
            var afterRemove = await svc.ListInstalledAsync();
            var gone = afterRemove.All(m => !string.Equals(m.Identifier, target, StringComparison.OrdinalIgnoreCase));
            if (!gone) throw new InvalidOperationException("卸载后仍出现在已装列表：" + target);

            var plan = await svc.GetInstallPlanAsync(target);
            if (plan is null || plan.FailureReason is not null)
                throw new InvalidOperationException("卸载后重新解析失败：" + (plan?.FailureReason ?? "null"));
            await svc.ExecutePlanAsync(plan, new LogProgress());

            var afterInstall = await svc.ListInstalledAsync();
            var back = afterInstall.FirstOrDefault(m => string.Equals(m.Identifier, target, StringComparison.OrdinalIgnoreCase));
            if (back is null) throw new InvalidOperationException("重装失败，列表里没有：" + target);
            return $"{target} 卸载→重装成功，版本 {back.Version}（原 {beforeVersion}），计划含 {plan.ToInstall.Count} 项";
        });

        await CaseAsync("live/cache-clear", async () =>
        {
            var before = await svc.GetCacheStatsAsync();
            await svc.ClearCacheAsync();
            var after = await svc.GetCacheStatsAsync();
            if (after is { FileCount: > 0 })
                throw new InvalidOperationException($"清理后仍有 {after.FileCount} 个缓存文件");
            return $"清理前 {before?.FileCount} 个/{before?.TotalBytes / 1024} KB，清理后 {after?.FileCount} 个";
        });

        await CaseAsync("live/import-invalid-file", async () =>
        {
            var tmp = Path.Combine(Path.GetTempPath(), "pcl-selftest-not-a-mod.txt");
            File.WriteAllText(tmp, "this is not a mod package");
            var result = await svc.ImportCacheFilesAsync(new[] { tmp });
            File.Delete(tmp);
            if (result.Imported != 0) throw new InvalidOperationException("垃圾文件竟被导入：" + result.Imported);
            return $"拒绝导入 {result.Failed.Count} 个（Imported={result.Imported}）";
        });

        await CaseAsync("live/modpack-build-parse", async () =>
        {
            var installed = await svc.ListInstalledAsync();
            var kspVersion = KspSettings.Current.KspRootPath is { Length: > 0 } root
                ? new KspInstanceService().Probe(root)?.Version
                : null;
            var json = CkanModpack.Build(installed, kspVersion, "pclksp.selftest");
            var ids = CkanModpack.Parse(json);
            var managed = installed.Count(m => m.IsInstalled && !m.IsAutodetected && !string.IsNullOrWhiteSpace(m.Identifier));
            if (ids.Count == 0) throw new InvalidOperationException("导出的清单解析回来是空");
            if (ids.Count < managed - 1)
                throw new InvalidOperationException($"导出 {managed} 个 → 解析 {ids.Count} 个，丢失过多");
            return $"生成 {json.Length} 字符 metapackage，解析回 {ids.Count} 个依赖（已装管理项 {managed}）";
        });

        await CaseAsync("live/launch-ksp-process", async () =>
        {
            var root = KspSettings.Current.KspRootPath;
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("未配置 KSP 路径");
            var exe = Path.Combine(root, "KSP_x64.exe");
            if (!File.Exists(exe)) exe = Path.Combine(root, "KSP.exe");
            if (!File.Exists(exe)) throw new InvalidOperationException("找不到 KSP 可执行文件");
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = root,
                UseShellExecute = true
            });
            if (p is null) throw new InvalidOperationException("Process.Start 返回 null");
            var pid = p.Id;
            await Task.Delay(8000);
            var alive = !p.HasExited;
            try
            {
                if (alive) p.Kill(true);
            }
            catch (System.Exception innerEx)
            {
                PCL.Core.Logging.Swallowed.Report(innerEx);
            }
            if (!alive) throw new InvalidOperationException("KSP 启动后 8 秒内就退出了，可能启动崩溃");
            return $"{Path.GetFileName(exe)} 启动成功并存活 8 秒（PID {pid}），已结束";
        });
    }

    #endregion
}
