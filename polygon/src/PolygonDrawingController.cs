using System;

namespace Ink_Canvas.Plugins.Polygon
{
    /// <summary>
    /// 多边形绘制控制器（骨架）：负责一次绘制会话的输入钩子、临时网格与取点交互。
    /// 完整交互流程在后续批次实现。
    /// </summary>
    internal sealed class PolygonDrawingController
    {
        private readonly IPluginHost _host;
        private bool _finished;

        /// <summary>绘制会话结束（闭合 / Esc 取消 / 模式切换保存）时触发一次。</summary>
        public event EventHandler Finished;

        public PolygonDrawingController(IPluginHost host)
        {
            _host = host;
        }

        public void Start()
        {
            _host.ShowNotification("多边形绘制：点击选择起点，Esc 取消");
        }

        public void Cancel()
        {
            Finish();
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            try { Finished?.Invoke(this, EventArgs.Empty); } catch { }
        }
    }
}
