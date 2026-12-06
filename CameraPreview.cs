using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Windows.Forms;

namespace BigButton
{
    // One video-only DirectShow graph connected to the built-in laptop camera.
    sealed class CameraPreview : Form
    {
        const string HardwareId = "vid_04f2&pid_b40e&mi_00";
        object graph, builder, source, renderer;
        IWindowlessVideo video;

        internal CameraPreview()
        {
            Text = "Камера — F11: весь экран";
            ClientSize = new Size(800, 450);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.Black;
            SetStyle(ControlStyles.Opaque, true);
        }

        internal void Start(CancellationToken token)
        {
            source = FindCamera();
            graph = Create("E436EBB3-524F-11CE-9F53-0020AF0BA770");
            builder = Create("BF87B6E1-8C27-11D0-B3F0-00AA003761C5");
            renderer = Create("51B4ABF3-748F-4E3B-A276-C828330E926A");
            var filters = (IGraphBuilder)graph;
            var capture = (ICaptureGraph)builder;
            Check(capture.SetFiltergraph(filters));
            Check(filters.AddFilter((IBaseFilter)source, "HP TrueVision HD"));
            Check(filters.AddFilter((IBaseFilter)renderer, "Video renderer"));
            Check(((IRendererConfig)renderer).SetRenderingMode(2)); // Windowless
            video = (IWindowlessVideo)renderer;
            Check(video.SetVideoClippingWindow(Handle));
            Check(video.SetAspectRatioMode(1)); // Letterbox
            var preview = new Guid("FB6C4282-0353-11D1-905F-0000C0CC16BA");
            var videoType = new Guid("73646976-0000-0010-8000-00AA00389B71");
            Check(capture.RenderStream(ref preview, ref videoType, source, IntPtr.Zero, (IBaseFilter)renderer));
            ResizeVideo();
            Check(((IMediaControl)graph).Run());

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 2500)
            {
                token.ThrowIfCancellationRequested();
                IntPtr dib;
                int status = video.GetCurrentImage(out dib);
                if (dib != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(dib);
                    if (status >= 0) return;
                }
                token.WaitHandle.WaitOne(50);
            }
            throw new InvalidOperationException("Камера не передала первый кадр. Проверьте доступ к камере и закройте другие программы, которые её используют.");
        }

        static object FindCamera()
        {
            object devices = Create("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
            IEnumMoniker list = null;
            try
            {
                var category = new Guid("860BB310-5D01-11D0-BD3B-00A0C911CE86");
                Check(((IDeviceEnumerator)devices).CreateClassEnumerator(ref category, out list, 0));
                var entry = new IMoniker[1];
                while (list != null && list.Next(1, entry, IntPtr.Zero) == 0)
                {
                    try
                    {
                        string path;
                        entry[0].GetDisplayName(null, null, out path);
                        if (path.IndexOf(HardwareId, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var filter = new Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770");
                        object device;
                        entry[0].BindToObject(null, null, ref filter, out device);
                        return device;
                    }
                    finally { Marshal.ReleaseComObject(entry[0]); }
                }
                throw new InvalidOperationException("Встроенная камера HP TrueVision HD недоступна.");
            }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
                Marshal.ReleaseComObject(devices);
            }
        }

        void ResizeVideo()
        {
            if (video == null || ClientSize.Width == 0 || ClientSize.Height == 0) return;
            var rect = new VideoRect { Right = ClientSize.Width, Bottom = ClientSize.Height };
            video.SetVideoPosition(IntPtr.Zero, ref rect);
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ResizeVideo();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (video == null) { e.Graphics.Clear(Color.Black); return; }
            IntPtr dc = e.Graphics.GetHdc();
            try { video.RepaintVideo(Handle, dc); }
            finally { e.Graphics.ReleaseHdc(dc); }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x007e && video != null) video.DisplayModeChanged();
            base.WndProc(ref message);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys key)
        {
            if (key == Keys.F11 || (key == Keys.Escape && FormBorderStyle == FormBorderStyle.None))
            {
                bool full = FormBorderStyle == FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                FormBorderStyle = full ? FormBorderStyle.Sizable : FormBorderStyle.None;
                if (!full) WindowState = FormWindowState.Maximized;
                return true;
            }
            return base.ProcessCmdKey(ref message, key);
        }

        protected override void Dispose(bool disposing)
        {
            if (graph != null)
            {
                ((IMediaControl)graph).Stop();
                video = null;
                if (builder != null) Marshal.ReleaseComObject(builder);
                Marshal.ReleaseComObject(graph);
                graph = builder = null;
            }
            if (source != null) { Marshal.ReleaseComObject(source); source = null; }
            if (renderer != null) { Marshal.ReleaseComObject(renderer); renderer = null; }
            base.Dispose(disposing);
        }

        static object Create(string clsid) { return Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(clsid))); }
        static void Check(int status) { Marshal.ThrowExceptionForHR(status); }

        [StructLayout(LayoutKind.Sequential)]
        struct VideoRect { public int Left, Top, Right, Bottom; }

        [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDeviceEnumerator
        {
            [PreserveSig] int CreateClassEnumerator(ref Guid category, out IEnumMoniker list, int flags);
        }

        [ComImport, Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IGraphBuilder
        {
            [PreserveSig] int AddFilter(IBaseFilter filter, [MarshalAs(UnmanagedType.LPWStr)] string name);
        }

        [ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IBaseFilter { }

        // Unused entries retain the native vtable order.
        [ComImport, Guid("93E5A4E0-2D50-11D2-ABFA-00A0C9C6E38D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ICaptureGraph
        {
            [PreserveSig] int SetFiltergraph(IGraphBuilder graph);
            void GetFiltergraph();
            void SetOutputFileName();
            void FindInterface();
            [PreserveSig] int RenderStream(ref Guid category, ref Guid type, [MarshalAs(UnmanagedType.IUnknown)] object source,
                IntPtr compressor, IBaseFilter renderer);
        }

        [ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IMediaControl
        {
            [PreserveSig] int Run();
            [PreserveSig] int Pause();
            [PreserveSig] int Stop();
        }

        [ComImport, Guid("5A804648-4F66-4867-9C43-4F5C822CF1B8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IRendererConfig
        {
            void SetImageCompositor();
            void SetNumberOfStreams();
            void GetNumberOfStreams();
            void SetRenderingPrefs();
            void GetRenderingPrefs();
            [PreserveSig] int SetRenderingMode(int mode);
        }

        [ComImport, Guid("8F537D09-F85E-4414-B23B-502E54C79927"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IWindowlessVideo
        {
            void GetNativeVideoSize();
            void GetMinIdealVideoSize();
            void GetMaxIdealVideoSize();
            [PreserveSig] int SetVideoPosition(IntPtr source, ref VideoRect destination);
            void GetVideoPosition();
            void GetAspectRatioMode();
            [PreserveSig] int SetAspectRatioMode(int mode);
            [PreserveSig] int SetVideoClippingWindow(IntPtr window);
            [PreserveSig] int RepaintVideo(IntPtr window, IntPtr dc);
            [PreserveSig] int DisplayModeChanged();
            [PreserveSig] int GetCurrentImage(out IntPtr dib);
        }
    }
}
