using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ink_Canvas.Plugins;

namespace Ink_Canvas.Plugins.FunctionGraph
{
    /// <summary>
    /// 函数绘图插件：向「图形」面板注册「函数」工具项（浮动栏 + 白板栏，卸载后消失）。
    /// 点击后弹出手写窗口（自动识别 + 可手动修改），确定后在画布上两段式放置
    /// （单击定原点 → 拖右上角定范围），经宿主扩展点插入函数图像元素。
    /// </summary>
    public class FunctionGraphPlugin : IPlugin
    {
        public PluginManifest Manifest { get; private set; }

        private IPluginHost _host;
        private CanvasPlacementController _placement;
        private DateTime _lastToolActivationUtc = DateTime.MinValue;
        private bool _toolPressing;
        private bool _toolTouchPressing;

        public void Initialize(IPluginHost host)
        {
            _host = host;
            Manifest = new PluginManifest
            {
                Id = "ink-canvas.function-graph",
                Name = "函数绘图",
                Version = "1.3.3"
            };

            try
            {
                _host.RegisterShapeTool("function-graph", 900, BuildToolButton);
                _host.Log("函数绘图插件已注册「图形」面板工具", PluginLogLevel.Event);
            }
            catch (Exception ex)
            {
                _host.Log("函数绘图插件注册图形面板工具失败: " + ex.Message, PluginLogLevel.Error);
            }
        }

        public void Shutdown()
        {
            try
            {
                if (_placement != null)
                {
                    _placement.Cancel();
                    _placement = null;
                }
            }
            catch { }

            try
            {
                _host?.UnregisterShapeTool("function-graph");
            }
            catch { }

            _host?.Log("函数绘图插件已关闭", PluginLogLevel.Event);
        }

        /// <summary>工具按钮：字体「ƒ」样式，前景色随宿主面板主题（继承宿主行级 TextElement.Foreground）。</summary>
        private UIElement BuildToolButton()
        {
            // 与「图形」面板内置图标一致：26×26 的方形单元格，字形在其中居中。
            // 宿主统一网格（ApplyShapeGrid）会按同一规则摆放所有图标，尺寸/行列严格对齐。
            var text = new TextBlock
            {
                Text = "ƒ",
                FontSize = 26,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
                // Foreground 不设置：由宿主工具行通过 TextElement.Foreground 继承主题色
            };

            var glyph = new Viewbox
            {
                Child = text,
                Width = 26,
                Height = 26,
                Stretch = Stretch.Uniform
            };

            var border = new Border
            {
                Width = 26,
                Height = 26,
                Child = glyph,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "函数：手写 f(x) 并在画布上放置函数图像"
            };

            // 与宿主自家图形按钮一致：必须先在同一元素上按下，松开才生效——
            // 否则图形面板展开/收起时，面板开关按钮的"松开"动作恰好落在
            // 本按钮上方（面板末行紧贴面板开关），会导致窗口"自动"打开
            border.MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Left) _toolPressing = true;
            };
            border.MouseUp += (s, e) =>
            {
                if (!_toolPressing || e.ChangedButton != MouseButton.Left) return;
                _toolPressing = false;
                OpenGraphWindow();
            };
            border.TouchDown += (s, e) => _toolTouchPressing = true;
            border.TouchUp += (s, e) =>
            {
                e.Handled = true;
                if (!_toolTouchPressing) return;
                _toolTouchPressing = false;
                // 触摸提升链（Touch→Stylus→Mouse）尚未结束时同步打开模态窗口，
                // 会让随后弹窗内的触摸被系统当成上一次交互的尾巴而失效（鼠标路径不受影响）。
                // 延后到本次输入事件栈结束后再开窗口，弹窗内即可正常触摸点击。
                border.Dispatcher.BeginInvoke(new Action(OpenGraphWindow), DispatcherPriority.Input);
            };

            // 宿主只会把工具追加到面板末行；这里在挂载后主动归位到第一横排末尾。
            border.Loaded += (s, e) =>
            {
                if (Environment.GetEnvironmentVariable("ICU_FUNCTION_NO_MOVE") == "1") return;
                MoveToRow(border, 0, 0);
            };
            return border;
        }

        // ===== 归位到「图形」面板第一横排末尾 =====

        /// <summary>
        /// 把工具从宿主追加的末行移动到指定行（rowIndex，0 起）的最右端。
        /// 面板结构由 XAML 预定义，前三行始终存在；仍带短时重试以兼容面板晚就绪。
        /// 移动后若原行变空则一并移除，并异步触发宿主重算面板尺寸（Loaded 处于布局 pass 内，不可同步 Measure）。
        /// </summary>
        private void MoveToRow(FrameworkElement self, int rowIndex, int attempt)
        {
            try
            {
                if (_host == null) return;
                if (!(self.Parent is Panel currentRow)) return;
                if (!(currentRow.Parent is Panel panel)) return;

                if (rowIndex >= panel.Children.Count)
                {
                    if (attempt < 50) ScheduleRowMove(self, rowIndex, attempt + 1);
                    return;
                }
                if (!(panel.Children[rowIndex] is Panel targetRow)) return;

                bool alreadyAtEnd = ReferenceEquals(targetRow, currentRow)
                    && currentRow.Children.Count > 0
                    && ReferenceEquals(currentRow.Children[currentRow.Children.Count - 1], self);
                if (alreadyAtEnd) return;

                currentRow.Children.Remove(self);
                targetRow.Children.Add(self);

                // 宿主为插件新建的行若因此变空，移除它，避免面板残留空行
                if (currentRow.Children.Count == 0 && !ReferenceEquals(currentRow, targetRow))
                {
                    panel.Children.Remove(currentRow);
                }

                self.Dispatcher.BeginInvoke((Action)(() =>
                {
                    try { _host.RefreshShapeToolLayout(); }
                    catch { }
                }), DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                _host?.Log("函数工具归位失败: " + ex.Message, PluginLogLevel.Warning);
            }
        }

        private void ScheduleRowMove(FrameworkElement self, int rowIndex, int attempt)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                MoveToRow(self, rowIndex, attempt);
            };
            timer.Start();
        }

        private void OpenGraphWindow()
        {
            // 一次触摸会同时产生 TouchUp 与提升出的 MouseUp；这里做短时抑制，
            // 否则同一个手势会把手写窗口打开两次（第一次关闭后立刻又弹一个）。
            DateTime now = DateTime.UtcNow;
            if (now - _lastToolActivationUtc < TimeSpan.FromMilliseconds(600)) return;
            _lastToolActivationUtc = now;

            try
            {
                // 上一次放置还没结束时再点工具，先安全收尾，避免两套输入钩子并存
                if (_placement != null)
                {
                    _placement.Cancel();
                    _placement = null;
                }

                var inkCanvas = _host.GetInkCanvas();
                if (inkCanvas == null)
                {
                    _host.ShowNotification("函数绘图：当前画布不可用");
                    return;
                }

                // 进入函数绘图前收起「图形」面板（用户已钉住时不收），
                // 与多边形/立体图形插件一致，避免面板遮挡手写窗口与画布放置。
                // 函数图像是 UIElement 而非 Stroke，不会触发笔迹的自动隐藏链，故需显式收起。
                try { _host.HideShapePanelIfNotPinned(); } catch { }

                var window = new FunctionGraphWindow(_host);
                var owner = _host.MainWindow;
                if (owner != null && owner.IsLoaded)
                {
                    window.Owner = owner;
                }

                var confirmed = window.ShowDialog();
                if (confirmed == true && window.Result != null)
                {
                    _placement = new CanvasPlacementController(_host, window.Result);
                    _placement.Start();
                }
            }
            catch (Exception ex)
            {
                _host.Log("函数绘图：打开窗口失败 " + ex, PluginLogLevel.Error);
                // 窗口打不开多为插件程序集/资源损坏或未正确安装：通知里带上具体原因，
                // 并自动跳转到插件工坊（设置中），便于用户重装/更新本插件
                var reason = ex.Message;
                if (reason.Length > 120) reason = reason.Substring(0, 120) + "…";
                _host.ShowNotification("函数绘图：打开窗口失败（" + reason + "），正在打开插件工坊，可尝试重装本插件");
                try { _host.TriggerRoute("settings:plugin-workshop"); } catch { }
            }
        }
    }
}
