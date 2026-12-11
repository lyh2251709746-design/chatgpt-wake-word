using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace ChatGptWake
{
    sealed class Composer
    {
        public string ThreadName;
        public string Text;
        public AutomationElement Dictate;
        public AutomationElement Stop;
        public AutomationElement Cancel;
        public AutomationElement Send;

        public bool CanStart
        {
            get { return Dictate != null && Send == null && Text != null && string.IsNullOrWhiteSpace(Text); }
        }
    }

    sealed class ChatUi
    {
        private static readonly Condition Edit = new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.Edit);
        private static readonly Condition Dictate = Button("听写", "聽寫", "Dictate");
        private static readonly Condition Stop = Button("停止听写", "停止聽寫", "Stop dictation");
        private static readonly Condition Cancel = Button("取消听写", "取消聽寫", "Cancel dictation");
        private static readonly Condition Send = Button("发送", "发送消息", "傳送", "傳送訊息", "送出", "Send", "Send message");

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId,
            ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out object accessible);

        public static IntPtr[] Windows()
        {
            var foreground = GetForegroundWindow();
            var windows = new System.Collections.Generic.List<IntPtr>();
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
            {
                using (process)
                {
                    try
                    {
                        var window = process.MainWindowHandle;
                        if (window != IntPtr.Zero && !IsIconic(window)) windows.Add(window);
                    }
                    catch (InvalidOperationException) { }
                }
            }
            return windows.Count <= 1 ? windows.ToArray() : windows.Where(window => window == foreground).ToArray();
        }

        public Composer Read(IntPtr window)
        {
            if (!IsWindow(window) || IsIconic(window)) return new Composer();
            // Requesting the MSAA client exposes the Chromium renderer to UI Automation.
            var accessibleId = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
            object accessible;
            AccessibleObjectFromWindow(window, unchecked((uint)-4), ref accessibleId, out accessible);
            try
            {
                var root = AutomationElement.FromHandle(window);
                var dictate = Find(root, Dictate);
                var cancel = Find(root, Cancel);
                var anchor = dictate ?? cancel ?? Find(root, Send);
                if (anchor == null) return new Composer();

                var walker = TreeWalker.RawViewWalker;
                var group = walker.GetParent(anchor);
                while (group != null && !group.Current.ClassName.Contains("ComposerLayoutBody"))
                    group = walker.GetParent(group);
                if (group == null) return new Composer();

                var document = group;
                while (document != null && document.Current.ControlType != ControlType.Document)
                    document = walker.GetParent(document);
                if (document == null) return new Composer();
                return new Composer
                {
                    ThreadName = document.Current.Name + "|" + string.Join(".", document.GetRuntimeId()),
                    Text = ReadText(FindEditor(group, walker)),
                    Dictate = dictate,
                    Cancel = cancel,
                    Stop = Find(group, Stop),
                    Send = Find(group, Send)
                };
            }
            catch (ElementNotAvailableException) { return new Composer(); }
            finally
            {
                if (accessible != null && Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible);
            }
        }

        public static void Invoke(AutomationElement element)
        {
            try { ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke(); }
            catch (ElementNotAvailableException ex) { throw new InvalidOperationException("听写控件已变化", ex); }
        }

        private static string ReadText(AutomationElement edit)
        {
            if (edit == null || edit.Current.IsOffscreen) return null;
            object pattern;
            if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                return ((ValuePattern)pattern).Current.Value;
            if (edit.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return ((TextPattern)pattern).DocumentRange.GetText(-1);
            return null;
        }

        private static AutomationElement FindEditor(AutomationElement group, TreeWalker walker)
        {
            for (var child = walker.GetFirstChild(group); child != null; child = walker.GetNextSibling(child))
                if (child.Current.ControlType == ControlType.Edit && !child.Current.IsOffscreen) return child;
            return group.FindFirst(TreeScope.Descendants, Edit);
        }

        private static AutomationElement Find(AutomationElement root, Condition condition)
        {
            var matches = root.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
                .Where(element => !element.Current.IsOffscreen && element.Current.IsEnabled).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private static Condition Button(params string[] labels)
        {
            return new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new OrCondition(labels.Select(label => (Condition)new PropertyCondition(
                    AutomationElement.NameProperty, label, PropertyConditionFlags.IgnoreCase)).ToArray()));
        }
    }

    sealed class MicrophoneMeter : IDisposable
    {
        private readonly IMeter meter;

        public MicrophoneMeter()
        {
            meter = OnDefaultDevice(device =>
            {
                var iid = typeof(IMeter).GUID;
                object instance;
                device.Activate(ref iid, 23, IntPtr.Zero, out instance);
                return (IMeter)instance;
            });
        }

        public static string DefaultInputName()
        {
            return OnDefaultDevice(device =>
            {
                IPropertyStore store;
                device.OpenPropertyStore(0, out store);
                try
                {
                    var key = new PropertyKey
                    {
                        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
                        PropertyId = 14
                    };
                    PropertyValue value;
                    store.GetValue(ref key, out value);
                    try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : ""; }
                    finally { PropVariantClear(ref value); }
                }
                finally { Marshal.ReleaseComObject(store); }
            });
        }

        private static T OnDefaultDevice<T>(Func<IDevice, T> action)
        {
            var enumerator = (IDeviceEnumerator)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
            IDevice device;
            try { enumerator.GetDefaultAudioEndpoint(1, 0, out device); }
            finally { Marshal.ReleaseComObject(enumerator); }
            try { return action(device); }
            finally { Marshal.ReleaseComObject(device); }
        }

        public float Peak()
        {
            float level;
            meter.GetPeakValue(out level);
            return level;
        }

        public void Dispose() { Marshal.ReleaseComObject(meter); }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDeviceEnumerator
        {
            void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(int dataFlow, int role, out IDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDevice
        {
            void Activate(ref Guid iid, int context, IntPtr parameters,
                [MarshalAs(UnmanagedType.IUnknown)] out object instance);
            void OpenPropertyStore(int access, out IPropertyStore store);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMeter
        {
            void GetPeakValue(out float value);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            void GetValue(ref PropertyKey key, out PropertyValue value);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public uint PropertyId;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropertyValue
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropertyValue value);
    }
}
