using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

namespace NullHUD
{
    enum ScreenMode { Dashboard, Music, Gaming, Vitals, AlbumArt, GamingThermals, PureWallpaper, ClockOnly }

    static class AppPaths
    {
        public static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        public static string ConfPath { get { return Path.Combine(AppDir, "nullhud.conf"); } }
        public static string LegacyLovingcoolConf { get { return Path.Combine(AppDir, "lovingcool.conf"); } }
        public static string StatusPath { get { return Path.Combine(AppDir, "nullhud_status.txt"); } }
        public static string LogPath { get { return Path.Combine(AppDir, "nullhud.log"); } }
        public static string AmdBinPath { get { return Path.Combine(AppDir, "AMDFamily17.bin"); } }
        public static string IntelBinPath { get { return Path.Combine(AppDir, "IntelMSR.bin"); } }
        public static string WallpapersDir { get { return Path.Combine(AppDir, "wallpapers"); } }
    }

    static class NullLog
    {
        static readonly object Sync = new object();

        public static void Write(string msg)
        {
            lock (Sync)
            {
                try
                {
                    File.AppendAllText(AppPaths.LogPath,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg + Environment.NewLine);
                }
                catch { }
            }
        }
    }

    static class TextScriptHelper
    {
        public static bool HasNonLatinScript(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch <= 0x024F) continue;
                if (ch >= 0x2000 && ch <= 0x206F) continue;
                if (ch == 0x2122 || ch == 0x00B7) continue;
                return true;
            }
            return false;
        }

        public static bool ContainsKhmer(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if ((ch >= 0x1780 && ch <= 0x17FF) || (ch >= 0x19E0 && ch <= 0x19FF)) return true;
            }
            return false;
        }
    }

    // =========================================================================
    // LIVE LOCAL WEATHER FETCHER (wttr.in JSON, auto-retries if offline at boot)
    // =========================================================================
    sealed class WeatherFetcher
    {
        readonly object sync = new object();
        DateTime lastAttemptUtc = DateTime.MinValue;
        bool hasSuccess;
        volatile bool fetching;
        string lastCityQuery = "";

        public string TempText = "--";
        public string CityText = "LOCATING...";
        public string ConditionText = "";

        public void TriggerIfNeeded(string citySetting)
        {
            string query = string.IsNullOrWhiteSpace(citySetting) || citySetting.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "" : citySetting.Trim();
            if (fetching) return;

            DateTime now = DateTime.UtcNow;
            bool cityChanged = !string.Equals(query, lastCityQuery, StringComparison.OrdinalIgnoreCase);
            double intervalSec = hasSuccess ? 900.0 : 25.0;
            if (!cityChanged && (now - lastAttemptUtc).TotalSeconds < intervalSec) return;

            lastCityQuery = query;
            lastAttemptUtc = now;
            fetching = true;

            var t = new Thread(() => FetchWorker(query)) { IsBackground = true, Name = "WeatherFetcher" };
            t.Start();
        }

        public void FetchSyncOnce(string citySetting, int timeoutMs)
        {
            string query = string.IsNullOrWhiteSpace(citySetting) || citySetting.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "" : citySetting.Trim();
            lastCityQuery = query;
            lastAttemptUtc = DateTime.UtcNow;
            FetchInternal(query, timeoutMs);
        }

        void FetchWorker(string query)
        {
            try { FetchInternal(query, 6000); }
            finally { fetching = false; }
        }

        void FetchInternal(string query, int timeoutMs)
        {
            try
            {
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls; } catch { }
                string url = string.IsNullOrEmpty(query)
                    ? "https://wttr.in/?format=j1"
                    : "https://wttr.in/" + Uri.EscapeDataString(query) + "?format=j1";

                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "NullHUD/2.0";
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string json = sr.ReadToEnd();
                    var js = new JavaScriptSerializer();
                    var root = js.DeserializeObject(json) as Dictionary<string, object>;
                    if (root == null) return;

                    string tempC = null;
                    string desc = "";
                    string area = query;

                    object ccObj;
                    if (root.TryGetValue("current_condition", out ccObj))
                    {
                        var ccArr = ccObj as object[];
                        if (ccArr != null && ccArr.Length > 0)
                        {
                            var cc = ccArr[0] as Dictionary<string, object>;
                            if (cc != null)
                            {
                                object tObj;
                                if (cc.TryGetValue("temp_C", out tObj) && tObj != null)
                                    tempC = tObj.ToString().Trim();
                                object wdObj;
                                if (cc.TryGetValue("weatherDesc", out wdObj))
                                {
                                    var wdArr = wdObj as object[];
                                    if (wdArr != null && wdArr.Length > 0)
                                    {
                                        var wd0 = wdArr[0] as Dictionary<string, object>;
                                        object vObj;
                                        if (wd0 != null && wd0.TryGetValue("value", out vObj) && vObj != null)
                                            desc = vObj.ToString().Trim();
                                    }
                                }
                            }
                        }
                    }

                    object naObj;
                    if (string.IsNullOrEmpty(area) && root.TryGetValue("nearest_area", out naObj))
                    {
                        var naArr = naObj as object[];
                        if (naArr != null && naArr.Length > 0)
                        {
                            var na = naArr[0] as Dictionary<string, object>;
                            object anObj;
                            if (na != null && na.TryGetValue("areaName", out anObj))
                            {
                                var anArr = anObj as object[];
                                if (anArr != null && anArr.Length > 0)
                                {
                                    var an0 = anArr[0] as Dictionary<string, object>;
                                    object vObj;
                                    if (an0 != null && an0.TryGetValue("value", out vObj) && vObj != null)
                                        area = vObj.ToString().Trim();
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(tempC))
                    {
                        lock (sync)
                        {
                            TempText = tempC + "\u00b0C";
                            CityText = string.IsNullOrEmpty(area) ? "LOCAL" : area.ToUpperInvariant();
                            ConditionText = desc;
                            hasSuccess = true;
                        }
                    }
                }
            }
            catch { }
        }

        public void GetSnapshot(out string temp, out string city, out string cond)
        {
            lock (sync)
            {
                temp = TempText;
                city = CityText;
                cond = ConditionText;
            }
        }
    }

    // =========================================================================
    // NATIVE THERMALRIGHT TROFEO WINUSB DRIVER (0416:5408 / 0416:5409 LY Bulk)
    // =========================================================================
    sealed class TrofeoWinUsbDriver : IDisposable
    {
        static readonly Guid GuidTrofeoWinUsb = new Guid("3876E417-E089-4BCC-BBF8-47ABA55E46FB");
        static readonly Guid GuidUsbDevice = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        const uint DIGCF_PRESENT = 0x02;
        const uint DIGCF_DEVICEINTERFACE = 0x10;
        const uint GENERIC_READ = 0x80000000u;
        const uint GENERIC_WRITE = 0x40000000u;
        const uint FILE_SHARE_READ = 0x01u;
        const uint FILE_SHARE_WRITE = 0x02u;
        const uint OPEN_EXISTING = 3u;
        const uint FILE_FLAG_OVERLAPPED = 0x40000000u;
        const uint PIPE_TRANSFER_TIMEOUT = 0x03u;
        const uint RAW_IO = 0x07u;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct USB_INTERFACE_DESCRIPTOR
        {
            public byte bLength;
            public byte bDescriptorType;
            public byte bInterfaceNumber;
            public byte bAlternateSetting;
            public byte bNumEndpoints;
            public byte bInterfaceClass;
            public byte bInterfaceSubClass;
            public byte bInterfaceProtocol;
            public byte iInterface;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WINUSB_PIPE_INFORMATION
        {
            public int PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_Initialize(IntPtr deviceHandle, out IntPtr interfaceHandle);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_Free(IntPtr interfaceHandle);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte alternateInterfaceNumber, out USB_INTERFACE_DESCRIPTOR usbAltInterfaceDescriptor);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateInterfaceNumber, byte pipeIndex, out WINUSB_PIPE_INFORMATION pipeInformation);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId, uint policyType, uint valueLength, ref uint value);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_FlushPipe(IntPtr interfaceHandle, byte pipeId);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);
        [DllImport("winusb.dll", SetLastError = true)]
        static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);

        static ImageCodecInfo jpegCodec;
        IntPtr fileHandle = IntPtr.Zero;
        IntPtr winUsbHandle = IntPtr.Zero;
        byte outPipe;
        byte inPipe;
        bool isLy1;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Pm { get; private set; }
        public int Sub { get; private set; }
        public string DevicePath { get; private set; }
        public string LastError { get; private set; }
        public bool IsConnected { get { return winUsbHandle != IntPtr.Zero && fileHandle != IntPtr.Zero; } }

        public TrofeoWinUsbDriver()
        {
            Width = 1920;
            Height = 462;
        }

        public static string FindDevicePath()
        {
            string p = FindByGuid(GuidTrofeoWinUsb);
            if (!string.IsNullOrEmpty(p)) return p;
            return FindByGuid(GuidUsbDevice);
        }

        static string FindByGuid(Guid guid)
        {
            IntPtr hSet = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (hSet == IntPtr.Zero || hSet == new IntPtr(-1)) return null;
            try
            {
                for (uint idx = 0; idx < 64; idx++)
                {
                    var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
                    if (!SetupDiEnumDeviceInterfaces(hSet, IntPtr.Zero, ref guid, idx, ref ifData))
                        break;

                    uint reqSize = 0;
                    SetupDiGetDeviceInterfaceDetailW(hSet, ref ifData, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                    if (reqSize < 8 || reqSize > 4096) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, 0, IntPtr.Size == 8 ? 8 : 6);
                        uint outSize;
                        if (SetupDiGetDeviceInterfaceDetailW(hSet, ref ifData, detailBuf, reqSize, out outSize, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringUni(new IntPtr(detailBuf.ToInt64() + 4));
                            if (!string.IsNullOrEmpty(path))
                            {
                                string low = path.ToLowerInvariant();
                                if (low.Contains("vid_0416&pid_5408") || low.Contains("vid_0416&pid_5409"))
                                    return path;
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(detailBuf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(hSet); }
            return null;
        }

        public bool Connect()
        {
            Disconnect();
            string path = FindDevicePath();
            if (string.IsNullOrEmpty(path))
            {
                LastError = "Thermalright Trofeo USB not found";
                return false;
            }
            DevicePath = path;
            isLy1 = path.ToLowerInvariant().Contains("pid_5409");

            IntPtr hFile = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (hFile == IntPtr.Zero || hFile == new IntPtr(-1))
            {
                LastError = "WinUSB CreateFile err=" + Marshal.GetLastWin32Error();
                return false;
            }

            IntPtr hWin;
            if (!WinUsb_Initialize(hFile, out hWin))
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(hFile);
                LastError = "WinUsb_Initialize err=" + err;
                return false;
            }

            fileHandle = hFile;
            winUsbHandle = hWin;

            USB_INTERFACE_DESCRIPTOR desc;
            if (!WinUsb_QueryInterfaceSettings(winUsbHandle, 0, out desc))
            {
                LastError = "WinUsb_QueryInterfaceSettings failed";
                Disconnect();
                return false;
            }

            outPipe = 0;
            inPipe = 0;
            for (byte i = 0; i < desc.bNumEndpoints; i++)
            {
                WINUSB_PIPE_INFORMATION pi;
                if (WinUsb_QueryPipe(winUsbHandle, 0, i, out pi))
                {
                    if (pi.PipeType == 2) // UsbdPipeTypeBulk
                    {
                        if ((pi.PipeId & 0x80) != 0) inPipe = pi.PipeId;
                        else outPipe = pi.PipeId;
                    }
                }
            }

            if (outPipe == 0 || inPipe == 0)
            {
                LastError = string.Format("Bulk pipes missing (out=0x{0:X2}, in=0x{1:X2})", outPipe, inPipe);
                Disconnect();
                return false;
            }

            uint outTimeout = 2500;
            uint inTimeout = 1000;
            WinUsb_SetPipePolicy(winUsbHandle, outPipe, PIPE_TRANSFER_TIMEOUT, 4, ref outTimeout);
            WinUsb_SetPipePolicy(winUsbHandle, inPipe, PIPE_TRANSFER_TIMEOUT, 4, ref inTimeout);

            // Clear any stalled/leftover transfer state on the bulk pipes before handshake
            WinUsb_ResetPipe(winUsbHandle, outPipe);
            WinUsb_ResetPipe(winUsbHandle, inPipe);
            WinUsb_FlushPipe(winUsbHandle, inPipe);

            // LY Handshake: 2048-byte write -> 512-byte read (retry once if previous session aborted mid-frame)
            byte[] hs = new byte[2048];
            hs[0] = 0x02;
            hs[1] = 0xFF;
            hs[8] = 0x01;
            byte[] resp = new byte[512];
            bool ok = false;
            for (int attempt = 0; attempt < 2 && !ok; attempt++)
            {
                if (attempt > 0)
                {
                    WinUsb_ResetPipe(winUsbHandle, outPipe);
                    WinUsb_ResetPipe(winUsbHandle, inPipe);
                    WinUsb_FlushPipe(winUsbHandle, inPipe);
                    Thread.Sleep(150);
                }
                uint written;
                if (!WinUsb_WritePipe(winUsbHandle, outPipe, hs, (uint)hs.Length, out written, IntPtr.Zero) || written != hs.Length)
                {
                    LastError = "Handshake write err=" + Marshal.GetLastWin32Error();
                    continue;
                }
                uint got;
                if (!WinUsb_ReadPipe(winUsbHandle, inPipe, resp, (uint)resp.Length, out got, IntPtr.Zero) || got < 37)
                {
                    LastError = "Handshake read err=" + Marshal.GetLastWin32Error() + " got=" + got;
                    continue;
                }
                if (resp[0] != 0x03 || resp[1] != 0xFF || resp[8] != 0x01)
                {
                    LastError = string.Format("Handshake invalid reply [{0:X2} {1:X2} .. {2:X2}]", resp[0], resp[1], resp[8]);
                    continue;
                }
                ok = true;
            }
            if (!ok)
            {
                NullLog.Write("TrofeoWinUsbDriver.Connect failed: " + LastError);
                Disconnect();
                return false;
            }

            if (!isLy1)
            {
                int raw = resp[20] <= 3 ? 1 : resp[20];
                Pm = 64 + raw;
                Sub = resp[22] + 1;
            }
            else
            {
                Pm = 49 + resp[20];
                Sub = resp[22];
            }

            Width = 1920;
            Height = (Pm == 69) ? 440 : 462;
            LastError = null;
            NullLog.Write(string.Format("Native Trofeo WinUSB connected: PM={0} SUB={1} ({2}x{3}, out=0x{4:X2}, in=0x{5:X2})",
                Pm, Sub, Width, Height, outPipe, inPipe));
            return true;
        }

        readonly byte[] block4096 = new byte[4096];
        readonly byte[] block2048 = new byte[2048];
        readonly byte[] ackBuf = new byte[512];

        public bool SendFrame(Bitmap frame, int rotateDeg, bool fastMode = false, bool allowInPlaceRotate = false)
        {
            if (!IsConnected || frame == null) return false;
            byte[] jpeg = EncodeJpeg(frame, rotateDeg, fastMode, allowInPlaceRotate);
            if (jpeg == null || jpeg.Length == 0) return false;

            int totalSize = jpeg.Length;
            int numChunks = totalSize / 496 + 1;
            int lastDataLen = totalSize % 496;
            int paddedChunks = numChunks;
            if (!isLy1)
            {
                int rem4 = paddedChunks % 4;
                if (rem4 != 0) paddedChunks += (4 - rem4);
            }

            byte[] wire = new byte[paddedChunks * 512];
            byte cmd = isLy1 ? (byte)0x02 : (byte)0x01;
            for (int i = 0; i < numChunks; i++)
            {
                int off = i * 512;
                int dataLen = (i == numChunks - 1) ? lastDataLen : 496;
                wire[off + 0] = 0x01;
                wire[off + 1] = 0xFF;
                wire[off + 2] = (byte)(totalSize & 0xFF);
                wire[off + 3] = (byte)((totalSize >> 8) & 0xFF);
                wire[off + 4] = (byte)((totalSize >> 16) & 0xFF);
                wire[off + 5] = (byte)((totalSize >> 24) & 0xFF);
                wire[off + 6] = (byte)(dataLen & 0xFF);
                wire[off + 7] = (byte)((dataLen >> 8) & 0xFF);
                wire[off + 8] = cmd;
                wire[off + 9] = (byte)(numChunks & 0xFF);
                wire[off + 10] = (byte)((numChunks >> 8) & 0xFF);
                wire[off + 11] = (byte)(i & 0xFF);
                wire[off + 12] = (byte)((i >> 8) & 0xFF);
                if (dataLen > 0)
                    System.Buffer.BlockCopy(jpeg, i * 496, wire, off + 16, dataLen);
            }

            int pos = 0;
            while (pos < wire.Length)
            {
                int rem = wire.Length - pos;
                int writeSize = rem >= 4096 ? 4096 : (!isLy1 ? Math.Min(2048, rem) : rem);
                byte[] slice;
                if (writeSize == 4096)
                {
                    System.Buffer.BlockCopy(wire, pos, block4096, 0, 4096);
                    slice = block4096;
                }
                else if (writeSize == 2048)
                {
                    System.Buffer.BlockCopy(wire, pos, block2048, 0, 2048);
                    slice = block2048;
                }
                else
                {
                    slice = new byte[writeSize];
                    System.Buffer.BlockCopy(wire, pos, slice, 0, writeSize);
                }

                uint written;
                if (!WinUsb_WritePipe(winUsbHandle, outPipe, slice, (uint)writeSize, out written, IntPtr.Zero) || written != writeSize)
                {
                    LastError = "Frame write err=" + Marshal.GetLastWin32Error();
                    Disconnect();
                    return false;
                }
                pos += writeSize;
            }

            uint ackGot;
            if (!WinUsb_ReadPipe(winUsbHandle, inPipe, ackBuf, 512, out ackGot, IntPtr.Zero))
            {
                LastError = "Frame ACK err=" + Marshal.GetLastWin32Error();
                Disconnect();
                return false;
            }
            return true;
        }

        static byte[] EncodeJpeg(Bitmap src, int rotateDeg, bool fastMode, bool allowInPlaceRotate)
        {
            if (jpegCodec == null)
            {
                foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                    if (c.MimeType == "image/jpeg") { jpegCodec = c; break; }
            }

            Bitmap toSend = src;
            bool cloned = false;
            if (rotateDeg == 180)
            {
                if (allowInPlaceRotate)
                {
                    src.RotateFlip(RotateFlipType.Rotate180FlipNone);
                }
                else
                {
                    toSend = (Bitmap)src.Clone();
                    toSend.RotateFlip(RotateFlipType.Rotate180FlipNone);
                    cloned = true;
                }
            }

            try
            {
                long[] qualities = fastMode ? new long[] { 64L, 54L, 44L } : new long[] { 78L, 66L, 54L };
                int maxBytes = fastMode ? 110000 : 280000;
                for (int q = 0; q < qualities.Length; q++)
                {
                    using (var ms = new MemoryStream())
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, qualities[q]);
                        toSend.Save(ms, jpegCodec, ep);
                        byte[] data = ms.ToArray();
                        if (data.Length <= maxBytes || q == qualities.Length - 1) return data;
                    }
                }
                return null;
            }
            finally
            {
                if (cloned) toSend.Dispose();
                else if (rotateDeg == 180 && allowInPlaceRotate) src.RotateFlip(RotateFlipType.Rotate180FlipNone);
            }
        }

        public void Disconnect()
        {
            if (winUsbHandle != IntPtr.Zero)
            {
                try { WinUsb_Free(winUsbHandle); } catch { }
                winUsbHandle = IntPtr.Zero;
            }
            if (fileHandle != IntPtr.Zero)
            {
                try { CloseHandle(fileHandle); } catch { }
                fileHandle = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            Disconnect();
        }
    }

    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool FreeConsole();

        static void KillProcessByName(string name)
        {
            int selfPid = Process.GetCurrentProcess().Id;
            try
            {
                foreach (Process old in Process.GetProcessesByName(name))
                {
                    using (old)
                    {
                        if (old.Id == selfPid) continue;
                        try
                        {
                            old.CloseMainWindow();
                            if (!old.WaitForExit(900))
                            {
                                old.Kill();
                                old.WaitForExit(1500);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint uPeriod);

        [STAThread]
        static int Main(string[] args)
        {
            string previewSquare = null;
            string previewWide = null;
            string previewState = "dashboard";
            bool diag = false;
            bool openUi = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--lovingcool-preview-png" || a == "--preview-square") && i + 1 < args.Length) previewSquare = args[++i];
                else if ((a == "--preview-wide" || a == "--preview-png") && i + 1 < args.Length) previewWide = args[++i];
                else if (a == "--preview-state" && i + 1 < args.Length) previewState = args[++i].ToLowerInvariant();
                else if (a == "--diag" || a == "--lovingcool-diag" || a == "--dual-diag") diag = true;
                else if (a == "--ui") openUi = true;
                else if (a == "--openrgb-off")
                {
                    Config c = Config.Load(AppPaths.ConfPath);
                    OpenRgbPowerSync.ExecuteSync(true, c.OpenRgbProfile, c.OpenRgbOffProfile, msg => Console.WriteLine(msg));
                    return 0;
                }
                else if (a == "--openrgb-on")
                {
                    Config c = Config.Load(AppPaths.ConfPath);
                    OpenRgbPowerSync.ExecuteSync(false, c.OpenRgbProfile, c.OpenRgbOffProfile, msg => Console.WriteLine(msg));
                    return 0;
                }
                else if (a == "-h" || a == "--help")
                {
                    Console.WriteLine("NullHUD - Native Dual-Display Hardware Monitor & Visualizer");
                    Console.WriteLine("  --ui                                   Open NullHUD Control Center");
                    Console.WriteLine("  --diag                                 Print hardware, display & sensor diagnostics");
                    Console.WriteLine("  --preview-wide <png> --preview-state <dashboard|music|gaming>");
                    Console.WriteLine("  --preview-square <png> --preview-state <dashboard|music|gaming>");
                    return 0;
                }
            }

            Config cfg = Config.Load(AppPaths.ConfPath);

            if (diag)
            {
                var diagThread = new Thread(() => RunDiag(cfg));
                diagThread.SetApartmentState(ApartmentState.MTA);
                diagThread.Start();
                diagThread.Join();
                return 0;
            }

            if (previewSquare != null || previewWide != null)
            {
                int exitCode = 0;
                var mta = new Thread(() =>
                {
                    try
                    {
                        using (var sensors = new HardwareSensors())
                        using (var media = new MediaReader())
                        using (var audio = new WasapiCava(64))
                        {
                            sensors.Update();
                            media.Update();
                            sensors.Weather.FetchSyncOnce(cfg.WeatherCity, 3500);
                            Thread.Sleep(250);
                            sensors.Update();
                            audio.Update();

                            ScreenMode mode = ScreenMode.Dashboard;
                            if (previewState == "music") mode = ScreenMode.Music;
                            else if (previewState == "gaming") mode = ScreenMode.Gaming;

                            if (sensors.CpuTemp <= 0f)
                            {
                                try
                                {
                                    string stPath = File.Exists(AppPaths.StatusPath) ? AppPaths.StatusPath : Path.Combine(AppPaths.AppDir, "lovingcool_status.txt");
                                    if (File.Exists(stPath))
                                    {
                                        foreach (string ln in File.ReadAllLines(stPath))
                                        {
                                            string[] kv = ln.Split('=');
                                            if (kv.Length == 2)
                                            {
                                                float f;
                                                if (kv[0] == "cpu_temp" && float.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out f)) sensors.CpuTemp = f;
                                                else if (kv[0] == "cpu_power" && float.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out f)) sensors.CpuPower = f;
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }

                            if (mode == ScreenMode.Music)
                            {
                                if (string.IsNullOrEmpty(media.Title))
                                {
                                    media.Title = "Ocean Breeze";
                                    media.Artist = "ALL3RGY";
                                    media.Album = "NullBeat Sessions";
                                    media.Position = TimeSpan.FromSeconds(72);
                                    media.Duration = TimeSpan.FromSeconds(160);
                                    media.IsPlaying = true;
                                }
                                if (audio.PeakLevel < 0.02f) audio.InjectDemoSpectrum();
                            }
                            else if (mode == ScreenMode.Gaming)
                            {
                                sensors.InjectDemoGaming();
                            }

                            if (previewSquare != null)
                            {
                                using (Bitmap bmp = Renderer.RenderFrame(480, 480, cfg, sensors, media, audio, mode))
                                    bmp.Save(previewSquare, ImageFormat.Png);
                            }
                            if (previewWide != null)
                            {
                                using (Bitmap bmp = Renderer.RenderWideFrame(1920, 462, cfg, sensors, media, audio, mode))
                                    bmp.Save(previewWide, ImageFormat.Png);
                            }
                        }
                    }
                    catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); exitCode = 1; }
                });
                mta.SetApartmentState(ApartmentState.MTA);
                mta.Start();
                mta.Join();
                return exitCode;
            }

            bool createdNew = false;
            Mutex mutex = null;
            try
            {
                var sid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                var mSec = new MutexSecurity();
                mSec.AddAccessRule(new MutexAccessRule(sid, MutexRights.FullControl, AccessControlType.Allow));
                mutex = new Mutex(true, "Local\\NullHUD_SingleInstance_Mutex", out createdNew, mSec);
            }
            catch (UnauthorizedAccessException) { createdNew = false; }

            try
            {
                if (!createdNew)
                {
                    try
                    {
                        using (var ev = EventWaitHandle.OpenExisting("Local\\NullHUD_ShowUi", EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize))
                            ev.Set();
                    }
                    catch { }
                    return 0;
                }

                bool isAdmin = false;
                try
                {
                    var id = WindowsIdentity.GetCurrent();
                    isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch { }
                bool skipElevate = Array.Exists(args, a => string.Equals(a, "--no-elevate", StringComparison.OrdinalIgnoreCase));
                if (!isAdmin && !skipElevate)
                {
                    if (mutex != null) { try { mutex.ReleaseMutex(); } catch { } mutex.Dispose(); mutex = null; }
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = string.Join(" ", Array.ConvertAll(args, a => a.IndexOf(' ') >= 0 ? "\"" + a + "\"" : a)),
                            WorkingDirectory = AppPaths.AppDir,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        Process.Start(psi);
                        return 0;
                    }
                    catch { }
                }

                FreeConsole();
                KillProcessByName("lovingcool_lcd");
                KillProcessByName("trofeo_lcd");
                KillProcessByName("trofeo_lcd_core");

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, exArgs) => NullLog.Write("UI ThreadException: " + exArgs.Exception);

                try { timeBeginPeriod(1); } catch { }
                try
                {
                    using (var app = new TrayApp(cfg, openUi))
                    {
                        Application.Run();
                    }
                }
                finally { try { timeEndPeriod(1); } catch { } }
            }
            finally
            {
                if (mutex != null) mutex.Dispose();
            }
            return 0;
        }

        static void RunDiag(Config cfg)
        {
            Console.WriteLine("=== NullHUD Native Dual-Display Diagnostics ===");
            Console.WriteLine("App Dir: " + AppPaths.AppDir);
            Console.WriteLine("Config: " + cfg.ConfPath + " | mode=" + cfg.Mode + " | fps=" + cfg.IdleFps + "/" + cfg.ActiveFps +
                " | brightness=" + cfg.Brightness + "% | trofeo_rot=" + cfg.TrofeoRotate + " | sleep_sync=" + cfg.SyncMonitorSleep);
            string trofeoPath = TrofeoWinUsbDriver.FindDevicePath();
            Console.WriteLine("Thermalright Trofeo WinUSB: " + (trofeoPath ?? "NOT FOUND"));
            string port = SerialDriver.FindPort(cfg.Port);
            Console.WriteLine("Lovingcool AIO Serial Port: " + (port ?? "NOT FOUND"));
            using (var s = new HardwareSensors())
            {
                s.Update();
                s.Weather.FetchSyncOnce(cfg.WeatherCity, 3000);
                Thread.Sleep(250);
                s.Update();
                string wt, wc, wd;
                s.Weather.GetSnapshot(out wt, out wc, out wd);
                Console.WriteLine(string.Format("CPU: {0} ({1}) | Load={2:0}% | Temp={3:0}C | Power={4:0}W | Freq={5:0.00}GHz | PawnIO={6}",
                    s.CpuName, s.CpuShortName, s.CpuLoad, s.CpuTemp, s.CpuPower, s.CpuGhz, s.PawnStatus));
                Console.WriteLine(string.Format("GPU: {0} ({1}) | Load={2:0}% (Game {3:0}%) | Temp={4:0}C | Clock={5:0}MHz | Power={6:0}W | FPS={7:0}",
                    s.GpuName, s.GpuShortName, s.GpuLoad, s.EffectiveGameGpuLoad, s.GpuTemp, s.GpuClockMHz, s.GpuPower, s.GameFps));
                Console.WriteLine(string.Format("RAM: {0:0.0} / {1:0.0} GB ({2:0}%) | NET: D={3:0}KB/s U={4:0}KB/s | DISK: R={5:0.0}MB/s W={6:0.0}MB/s",
                    s.RamUsedGb, s.RamTotalGb, s.RamPercent, s.NetDownKbps, s.NetUpKbps, s.DiskReadMbps, s.DiskWriteMbps));
                Console.WriteLine(string.Format("Weather: {0} | {1} | {2}", wt, wc, wd));
                Console.WriteLine(string.Format("Game: Active={0} | Name='{1}'", s.IsGameProcessActive, s.GameTitle));
            }
            using (var m = new MediaReader())
            {
                m.Update();
                Console.WriteLine(string.Format("Media: Playing={0} | '{1}' - '{2}' ({3}) | Cover={4}",
                    m.IsPlaying, m.Artist, m.Title, m.Album,
                    m.CoverArt != null ? (m.CoverArt.Width + "x" + m.CoverArt.Height) : "null"));
            }
        }
    }

    class Config
    {
        public string Port = "auto";
        public string Mode = "auto"; // auto | dashboard | music | gaming | off
        public int Rotate = -1;      // Lovingcool: -1 = auto, or 0, 90, 180, 270
        public int TrofeoRotate = 180; // Thermalright Trofeo: 180 or 0
        public int ActiveFps = 25;
        public int IdleFps = 15;
        public Color ThemeColor = Color.FromArgb(0, 255, 255); // #00FFFF
        public int Brightness = 100;
        public bool GamingScreen = true;
        public int GamingGpuPercent = 50;
        public int GamingDelaySec = 1;
        public int GamingHoldSec = 2;
        public string ClockFormat = "12h";
        public string WeatherCity = "auto";
        public bool SyncMonitorSleep = true;
        public bool OpenRgbSync = true;
        public string OpenRgbProfile = "DRGB_Full2";
        public string OpenRgbOffProfile = "All_Off";
        public string Wallpaper = "matrix"; // matrix | cybergrid | starfield | aurora | none | custom file path
        public int WallpaperOpacity = 75;   // 20 - 100
        public string DisplayLayout = "duplicate"; // duplicate | split
        public string TrofeoMode = "auto";         // Split mode: auto | dashboard | music | gaming | wallpaper | clock | off
        public string LovingMode = "auto";         // Split mode: auto | vitals | album | thermals | dashboard | music | wallpaper | clock | off
        public string TrofeoWallpaper = "matrix";
        public int TrofeoOpacity = 75;
        public string LovingWallpaper = "matrix";
        public int LovingOpacity = 75;
        public string MusicWallpaper = "same"; // same | matrix | cybergrid | starfield | aurora | none | custom file (e.g. PNG)
        public double RgbFanSpeed = 0.50;      // OpenRGB fans cycle speed (0.10 - 2.00)
        public double RgbCableSpeed = 1.00;    // OpenRGB cable cover rain speed multiplier (0.25 - 2.50)
        public string ConfPath;

        public bool IsSplitMode { get { return string.Equals(DisplayLayout, "split", StringComparison.OrdinalIgnoreCase); } }
        public string GetEffectiveWallpaper(bool isWide, bool isMusicMode = false)
        {
            if (isMusicMode && !string.IsNullOrWhiteSpace(MusicWallpaper) &&
                !MusicWallpaper.Equals("same", StringComparison.OrdinalIgnoreCase))
                return MusicWallpaper;
            if (!IsSplitMode) return Wallpaper;
            return isWide ? TrofeoWallpaper : LovingWallpaper;
        }
        public int GetEffectiveOpacity(bool isWide)
        {
            if (!IsSplitMode) return WallpaperOpacity;
            return isWide ? TrofeoOpacity : LovingOpacity;
        }

        public static Config Load(string path)
        {
            var c = new Config { ConfPath = path };
            string sourcePath = path;
            if (!File.Exists(sourcePath) && File.Exists(AppPaths.LegacyLovingcoolConf))
                sourcePath = AppPaths.LegacyLovingcoolConf;

            if (!File.Exists(sourcePath))
            {
                c.Save();
                return c;
            }
            try
            {
                foreach (string raw in File.ReadAllLines(sourcePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    int hash = v.IndexOf(" #");
                    if (hash >= 0) v = v.Substring(0, hash).Trim();

                    if (k == "port") c.Port = v;
                    else if (k == "mode") c.Mode = v.ToLowerInvariant();
                    else if (k == "rotate")
                    {
                        if (v.Equals("auto", StringComparison.OrdinalIgnoreCase)) c.Rotate = -1;
                        else { int r; if (int.TryParse(v, out r)) c.Rotate = r; }
                    }
                    else if (k == "trofeo_rotate") { int r; if (int.TryParse(v, out r)) c.TrofeoRotate = (r == 0 ? 0 : 180); }
                    else if (k == "active_fps") { int f; if (int.TryParse(v, out f)) c.ActiveFps = Math.Max(5, Math.Min(60, f)); }
                    else if (k == "idle_fps") { int f; if (int.TryParse(v, out f)) c.IdleFps = Math.Max(1, Math.Min(30, f)); }
                    else if (k == "brightness") { int b; if (int.TryParse(v, out b)) c.Brightness = Math.Max(10, Math.Min(100, b)); }
                    else if (k == "gaming_screen") c.GamingScreen = !v.Equals("false", StringComparison.OrdinalIgnoreCase) && v != "0";
                    else if (k == "gaming_gpu_percent") { int g; if (int.TryParse(v, out g)) c.GamingGpuPercent = Math.Max(5, Math.Min(95, g)); }
                    else if (k == "gaming_delay") { int d; if (int.TryParse(v, out d)) c.GamingDelaySec = Math.Max(0, Math.Min(60, d)); }
                    else if (k == "gaming_hold") { int h; if (int.TryParse(v, out h)) c.GamingHoldSec = Math.Max(0, Math.Min(120, h)); }
                    else if (k == "clock_format") c.ClockFormat = v.ToLowerInvariant();
                    else if (k == "weather_city") c.WeatherCity = string.IsNullOrWhiteSpace(v) ? "auto" : v;
                    else if (k == "sync_monitor_sleep") c.SyncMonitorSleep = !v.Equals("false", StringComparison.OrdinalIgnoreCase) && v != "0";
                    else if (k == "openrgb_sync") c.OpenRgbSync = !v.Equals("false", StringComparison.OrdinalIgnoreCase) && v != "0";
                    else if (k == "openrgb_profile") c.OpenRgbProfile = string.IsNullOrWhiteSpace(v) ? "DRGB_Full2" : v;
                    else if (k == "openrgb_off_profile") c.OpenRgbOffProfile = string.IsNullOrWhiteSpace(v) ? "All_Off" : v;
                    else if (k == "wallpaper") c.Wallpaper = string.IsNullOrWhiteSpace(v) ? "matrix" : v;
                    else if (k == "wallpaper_opacity") { int op; if (int.TryParse(v, out op)) c.WallpaperOpacity = Math.Max(20, Math.Min(100, op)); }
                    else if (k == "display_layout") c.DisplayLayout = v.Equals("split", StringComparison.OrdinalIgnoreCase) ? "split" : "duplicate";
                    else if (k == "trofeo_mode") c.TrofeoMode = string.IsNullOrWhiteSpace(v) ? "auto" : v.ToLowerInvariant();
                    else if (k == "loving_mode") c.LovingMode = string.IsNullOrWhiteSpace(v) ? "auto" : v.ToLowerInvariant();
                    else if (k == "trofeo_wallpaper") c.TrofeoWallpaper = string.IsNullOrWhiteSpace(v) ? "matrix" : v;
                    else if (k == "trofeo_opacity") { int op; if (int.TryParse(v, out op)) c.TrofeoOpacity = Math.Max(20, Math.Min(100, op)); }
                    else if (k == "loving_wallpaper") c.LovingWallpaper = string.IsNullOrWhiteSpace(v) ? "matrix" : v;
                    else if (k == "loving_opacity") { int op; if (int.TryParse(v, out op)) c.LovingOpacity = Math.Max(20, Math.Min(100, op)); }
                    else if (k == "music_wallpaper") c.MusicWallpaper = string.IsNullOrWhiteSpace(v) ? "same" : v;
                    else if (k == "rgb_fan_speed") { double sp; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out sp)) c.RgbFanSpeed = Math.Max(0.10, Math.Min(2.00, sp)); }
                    else if (k == "rgb_cable_speed") { double sp; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out sp)) c.RgbCableSpeed = Math.Max(0.25, Math.Min(2.50, sp)); }
                    else if (k == "color")
                    {
                        string hex = v.TrimStart('#');
                        if (hex.Length == 6)
                        {
                            int rgb;
                            if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb))
                                c.ThemeColor = Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
                        }
                    }
                }
            }
            catch { }
            if (!File.Exists(path)) c.Save();
            return c;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# NullHUD Native Dual-Display Configuration");
                sb.AppendLine("# Changes to this file are reloaded automatically!");
                sb.AppendLine();
                sb.AppendLine("port = " + Port + "               # Lovingcool COM port: auto, or COM5");
                sb.AppendLine("mode = " + Mode + "               # auto | dashboard | music | gaming | off");
                sb.AppendLine("trofeo_rotate = " + TrofeoRotate + "        # Thermalright Trofeo rotation: 180 | 0");
                sb.AppendLine("rotate = " + (Rotate < 0 ? "auto" : Rotate.ToString()) + "             # Lovingcool rotation: auto | 0 | 90 | 180 | 270");
                sb.AppendLine(string.Format("color = #{0:X2}{1:X2}{2:X2}          # Theme accent color (#00FFFF)", ThemeColor.R, ThemeColor.G, ThemeColor.B));
                sb.AppendLine("active_fps = " + ActiveFps + "           # FPS during music / gaming");
                sb.AppendLine("idle_fps = " + IdleFps + "              # FPS on system dashboard");
                sb.AppendLine("brightness = " + Brightness + "          # 10 - 100 (applies to both displays)");
                sb.AppendLine("clock_format = " + ClockFormat + "        # 12h | 24h");
                sb.AppendLine("weather_city = " + WeatherCity + "        # auto (GeoIP) or city name");
                sb.AppendLine("sync_monitor_sleep = " + (SyncMonitorSleep ? "true" : "false") + " # Turn off both screens when main monitor sleeps");
                sb.AppendLine("openrgb_sync = " + (OpenRgbSync ? "true" : "false") + "       # Turn off OpenRGB LEDs on monitor/PC sleep & resume on wake");
                sb.AppendLine("openrgb_profile = " + OpenRgbProfile + " # Active OpenRGB profile to restore on wake/boot");
                sb.AppendLine("openrgb_off_profile = " + OpenRgbOffProfile + " # OpenRGB blackout profile for sleep");
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "rgb_fan_speed = {0:0.00}     # Fan RGB wave speed (0.10 - 2.00, default 0.50)", RgbFanSpeed));
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "rgb_cable_speed = {0:0.00}   # Cable cover rain speed multiplier (0.25 - 2.50, default 1.00)", RgbCableSpeed));
                sb.AppendLine("wallpaper = " + Wallpaper + "         # matrix | cybergrid | starfield | aurora | none | filename/path");
                sb.AppendLine("wallpaper_opacity = " + WallpaperOpacity + "   # 20 - 100 (background opacity behind HUD cards)");
                sb.AppendLine("display_layout = " + DisplayLayout + "  # duplicate | split");
                sb.AppendLine("trofeo_mode = " + TrofeoMode + "           # Split: auto | dashboard | music | gaming | wallpaper | clock | off");
                sb.AppendLine("loving_mode = " + LovingMode + "           # Split: auto | vitals | album | thermals | dashboard | music | wallpaper | clock | off");
                sb.AppendLine("trofeo_wallpaper = " + TrofeoWallpaper + " # Split: Thermalright wallpaper");
                sb.AppendLine("trofeo_opacity = " + TrofeoOpacity + "      # Split: Thermalright opacity (20-100)");
                sb.AppendLine("loving_wallpaper = " + LovingWallpaper + " # Split: Lovingcool wallpaper");
                sb.AppendLine("loving_opacity = " + LovingOpacity + "      # Split: Lovingcool opacity (20-100)");
                sb.AppendLine("music_wallpaper = " + MusicWallpaper + "   # Optional separate wallpaper for Music Mode (same = normal)");
                sb.AppendLine();
                sb.AppendLine("# --- Automatic Gaming Screen ---");
                sb.AppendLine("gaming_screen = " + (GamingScreen ? "true" : "false") + "      # Auto-switch & lock Gaming Mode while a game is open");
                sb.AppendLine("gaming_gpu_percent = " + GamingGpuPercent + "   # Fallback GPU % threshold for unknown 3D apps");
                sb.AppendLine("gaming_delay = " + GamingDelaySec + "          # Seconds GPU stays above threshold before switching");
                sb.AppendLine("gaming_hold = " + GamingHoldSec + "           # Seconds gaming screen stays after non-locked GPU drops");
                File.WriteAllText(ConfPath, sb.ToString());
            }
            catch { }
        }
    }

    sealed class TelemetrySnapshot
    {
        public string MasterStatus = "Active";
        public string TrofeoStatus = "Connecting...";
        public string LovingcoolStatus = "Connecting...";
        public string CpuName = "CPU";
        public string CpuShortName = "CPU";
        public float CpuLoad;
        public float CpuTemp;
        public float CpuPower;
        public float CpuGhz;
        public string GpuName = "GPU";
        public string GpuShortName = "GPU";
        public float GpuLoad;
        public float WallpaperGpuLoad;
        public float EffectiveGpuLoad;
        public float GpuTemp;
        public float GpuHotspot;
        public float GpuClockMHz;
        public float GpuPower;
        public float RamUsedGb;
        public float RamTotalGb;
        public float RamPercent;
        public float NetDownKbps;
        public float NetUpKbps;
        public float DiskReadMbps;
        public float DiskWriteMbps;
        public string WeatherSummary = "--";
        public float GameFps;
        public string GameTitle = "ACTIVE GAME";
        public bool IsGameActive;
        public string MediaSummary = "None";
        public string PawnStatus = "";
        public DateTime UpdatedAt = DateTime.MinValue;
    }

    class TrayApp : IDisposable
    {
        public readonly Config cfg;
        readonly NotifyIcon tray;
        readonly Icon trayIcon;
        readonly DisplayPowerWatcher powerWatcher;
        readonly Thread mainWorker;
        readonly Thread trofeoWorker;
        readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
        readonly AutoResetEvent trofeoWakeEvent = new AutoResetEvent(false);
        readonly EventWaitHandle showUiEvent;
        readonly System.Windows.Forms.Timer uiTimer;
        readonly object snapLock = new object();
        readonly object sharedStateLock = new object();
        TelemetrySnapshot latestSnap = new TelemetrySnapshot();
        ControlCenterForm controlForm;

        volatile bool physicalMonitorOff;
        volatile bool manualScreenOff;
        volatile bool stopping;
        volatile bool reconnectRequested;
        volatile string lovingStatusText = "Starting...";
        volatile string trofeoStatusText = "Starting...";
        volatile ScreenMode currentActiveMode = ScreenMode.Dashboard;
        volatile bool currentEffectiveOff;

        HardwareSensors sharedSensors;
        MediaReader sharedMedia;
        WasapiCava sharedAudio;
        DateTime lastConfCheck = DateTime.UtcNow;
        DateTime lastConfWrite;

        public bool IsManualScreenOff { get { return manualScreenOff; } }
        public bool IsEffectiveOff { get { return manualScreenOff || (physicalMonitorOff && cfg.SyncMonitorSleep); } }
        public bool IsPhysicalMonitorOff { get { return physicalMonitorOff; } }

        public TrayApp(Config cfg, bool openUiOnStart)
        {
            this.cfg = cfg;
            if (this.cfg.Mode == "off") this.cfg.Mode = "auto";
            this.cfg.Save();
            if (File.Exists(cfg.ConfPath)) lastConfWrite = File.GetLastWriteTimeUtc(cfg.ConfPath);

            bool createdEv;
            var evSec = new EventWaitHandleSecurity();
            evSec.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                AccessControlType.Allow));
            showUiEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\NullHUD_ShowUi", out createdEv, evSec);

            var menu = new ContextMenuStrip();
            menu.Renderer = new ToolStripProfessionalRenderer(new CyanDarkColorTable());
            menu.BackColor = Color.FromArgb(6, 18, 26);
            menu.ForeColor = Color.FromArgb(220, 250, 255);

            var openUiItem = new ToolStripMenuItem("Open NullHUD Control Center...") { Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
            openUiItem.Click += (s, e) => ShowControlCenter();
            var masterItem = new ToolStripMenuItem("Displays: Initializing...") { Enabled = false };
            var trofeoItem = new ToolStripMenuItem("Thermalright: Starting...") { Enabled = false };
            var lcItem = new ToolStripMenuItem("Lovingcool: Starting...") { Enabled = false };
            menu.Items.Add(openUiItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(masterItem);
            menu.Items.Add(trofeoItem);
            menu.Items.Add(lcItem);
            menu.Items.Add(new ToolStripSeparator());

            var modeMenu = new ToolStripMenuItem("Master Mode (Both Screens)");
            var mAuto = new ToolStripMenuItem("Auto-Switch (Dashboard / Music / Gaming)", null, (s, e) => SetMasterMode("auto"));
            var mDash = new ToolStripMenuItem("System Dashboard Only", null, (s, e) => SetMasterMode("dashboard"));
            var mMusic = new ToolStripMenuItem("Music + Visualizer Only", null, (s, e) => SetMasterMode("music"));
            var mGame = new ToolStripMenuItem("Gaming Telemetry Only", null, (s, e) => SetMasterMode("gaming"));
            var mOff = new ToolStripMenuItem("Turn Off Both Screens", null, (s, e) => SetManualScreenOff(!manualScreenOff));
            modeMenu.DropDownItems.AddRange(new ToolStripItem[] { mAuto, mDash, mMusic, mGame, new ToolStripSeparator(), mOff });
            menu.Items.Add(modeMenu);

            var mSleepSync = new ToolStripMenuItem("Auto-Sleep With Main Monitor", null, (s, e) => SetSyncMonitorSleep(!cfg.SyncMonitorSleep));
            menu.Items.Add(mSleepSync);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Reconnect Displays", null, (s, e) => RequestReconnect());
            menu.Items.Add("Edit nullhud.conf", null, (s, e) => OpenFileInNotepad(cfg.ConfPath));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit NullHUD", null, (s, e) => ExitAll());

            menu.Opening += (s, e) =>
            {
                bool effOff = IsEffectiveOff;
                masterItem.Text = effOff
                    ? (manualScreenOff ? "State: Manual Screen Off (Both)" : "State: Monitor Sleep (Both Off)")
                    : string.Format("State: Active | Synced FPS {0}/{1} | Brightness {2}%", cfg.IdleFps, cfg.ActiveFps, cfg.Brightness);
                trofeoItem.Text = "Thermalright: " + trofeoStatusText;
                lcItem.Text = "Lovingcool: " + lovingStatusText;

                mAuto.Checked = !manualScreenOff && cfg.Mode == "auto";
                mDash.Checked = !manualScreenOff && cfg.Mode == "dashboard";
                mMusic.Checked = !manualScreenOff && cfg.Mode == "music";
                mGame.Checked = !manualScreenOff && cfg.Mode == "gaming";
                mOff.Checked = manualScreenOff;
                mSleepSync.Checked = cfg.SyncMonitorSleep;
            };

            trayIcon = CreateCyanIcon();
            tray = new NotifyIcon
            {
                Icon = trayIcon,
                Text = "NullHUD",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowControlCenter(); };
            tray.DoubleClick += (s, e) => ShowControlCenter();

            powerWatcher = new DisplayPowerWatcher(off =>
            {
                physicalMonitorOff = off;
                UpdateSleepState();
                wakeEvent.Set();
                trofeoWakeEvent.Set();
            });

            DateTime settleEnd = DateTime.UtcNow.AddMilliseconds(200);
            while (DateTime.UtcNow < settleEnd)
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
            UpdateSleepState();

            NullLog.Write("NullHUD native dual-display engine started (mode=" + cfg.Mode + ", fps=" + cfg.IdleFps + "/" + cfg.ActiveFps + ")");

            mainWorker = new Thread(RunMainLoop) { IsBackground = true, Name = "NullMainWorker" };
            mainWorker.SetApartmentState(ApartmentState.MTA);
            mainWorker.Start();

            trofeoWorker = new Thread(RunTrofeoLoop) { IsBackground = true, Name = "NullTrofeoWorker" };
            trofeoWorker.SetApartmentState(ApartmentState.MTA);
            trofeoWorker.Start();

            try { string sf = Path.Combine(AppPaths.AppDir, "nullhud.stop"); if (File.Exists(sf)) File.Delete(sf); } catch { }
            uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
            uiTimer.Tick += (s, e) =>
            {
                if (stopping) return;
                try
                {
                    string stopFlag = Path.Combine(AppPaths.AppDir, "nullhud.stop");
                    if (File.Exists(stopFlag))
                    {
                        try { File.Delete(stopFlag); } catch { }
                        NullLog.Write("Graceful stop requested via nullhud.stop");
                        ExitAll();
                        return;
                    }
                    if (showUiEvent.WaitOne(0)) ShowControlCenter();
                    string tip = IsEffectiveOff ? "NullHUD (Off)" : "NullHUD (" + cfg.Mode + ")";
                    if (tip.Length >= 63) tip = tip.Substring(0, 62);
                    if (tray.Text != tip) tray.Text = tip;
                }
                catch { }
            };
            uiTimer.Start();

            if (openUiOnStart) ShowControlCenter();
        }

        public TelemetrySnapshot GetSnapshot()
        {
            lock (snapLock) return latestSnap;
        }

        public void ShowControlCenter()
        {
            if (stopping) return;
            try
            {
                if (controlForm == null || controlForm.IsDisposed)
                    controlForm = new ControlCenterForm(this);
                if (!controlForm.Visible) controlForm.Show();
                if (controlForm.WindowState == FormWindowState.Minimized) controlForm.WindowState = FormWindowState.Normal;
                controlForm.BringToFront();
                controlForm.Activate();
                controlForm.RefreshUi();
            }
            catch (Exception ex) { NullLog.Write("ShowControlCenter error: " + ex); }
        }

        public void UpdateSleepState()
        {
            bool effOff = IsEffectiveOff;
            currentEffectiveOff = effOff;
            OpenRgbPowerSync.SetSpeeds(cfg.RgbFanSpeed, cfg.RgbCableSpeed);
            OpenRgbPowerSync.RequestState(effOff, cfg.OpenRgbSync, cfg.OpenRgbProfile, cfg.OpenRgbOffProfile, NullLog.Write);
        }

        public void SetMasterMode(string m)
        {
            manualScreenOff = false;
            cfg.Mode = (m ?? "auto").ToLowerInvariant();
            if (cfg.Mode == "off") { SetManualScreenOff(true); return; }
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            UpdateSleepState();
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetManualScreenOff(bool off)
        {
            manualScreenOff = off;
            UpdateSleepState();
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetMasterBrightness(int brightness)
        {
            cfg.Brightness = Math.Max(10, Math.Min(100, brightness));
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetSyncedFps(int idleFps, int activeFps)
        {
            cfg.IdleFps = Math.Max(1, Math.Min(30, idleFps));
            cfg.ActiveFps = Math.Max(5, Math.Min(60, activeFps));
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetRotate(int r)
        {
            cfg.Rotate = r;
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
        }

        public void SetTrofeoRotate(int r)
        {
            cfg.TrofeoRotate = (r == 0 ? 0 : 180);
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            trofeoWakeEvent.Set();
        }

        public void SetWeatherCity(string city)
        {
            cfg.WeatherCity = string.IsNullOrWhiteSpace(city) ? "auto" : city.Trim();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
        }

        public void SetSyncMonitorSleep(bool enabled)
        {
            cfg.SyncMonitorSleep = enabled;
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            UpdateSleepState();
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetWallpaper(string spec)
        {
            cfg.Wallpaper = string.IsNullOrWhiteSpace(spec) ? "matrix" : spec.Trim();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetWallpaperOpacity(int opacity)
        {
            cfg.WallpaperOpacity = Math.Max(20, Math.Min(100, opacity));
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetDisplayLayout(string layout)
        {
            cfg.DisplayLayout = string.Equals(layout, "split", StringComparison.OrdinalIgnoreCase) ? "split" : "duplicate";
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void SetTrofeoMode(string mode)
        {
            cfg.TrofeoMode = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            trofeoWakeEvent.Set();
        }

        public void SetLovingMode(string mode)
        {
            cfg.LovingMode = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
        }

        public void SetTrofeoWallpaper(string spec)
        {
            cfg.TrofeoWallpaper = string.IsNullOrWhiteSpace(spec) ? "matrix" : spec.Trim();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            trofeoWakeEvent.Set();
        }

        public void SetTrofeoOpacity(int opacity)
        {
            cfg.TrofeoOpacity = Math.Max(20, Math.Min(100, opacity));
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            trofeoWakeEvent.Set();
        }

        public void SetLovingWallpaper(string spec)
        {
            cfg.LovingWallpaper = string.IsNullOrWhiteSpace(spec) ? "matrix" : spec.Trim();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
        }

        public void SetLovingOpacity(int opacity)
        {
            cfg.LovingOpacity = Math.Max(20, Math.Min(100, opacity));
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
        }

        public void SetMusicWallpaper(string spec)
        {
            cfg.MusicWallpaper = string.IsNullOrWhiteSpace(spec) ? "same" : spec.Trim();
            cfg.Save();
            lastConfWrite = File.Exists(cfg.ConfPath) ? File.GetLastWriteTimeUtc(cfg.ConfPath) : DateTime.MinValue;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        public void RequestReconnect()
        {
            reconnectRequested = true;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
        }

        static void OpenFileInNotepad(string path)
        {
            try { if (File.Exists(path)) Process.Start("notepad.exe", "\"" + path + "\""); } catch { }
        }

        public void ExitAll()
        {
            stopping = true;
            manualScreenOff = false;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
            if (uiTimer != null) uiTimer.Stop();
            if (controlForm != null && !controlForm.IsDisposed) controlForm.ForceClose();
            try { if (trofeoWorker != null && trofeoWorker.IsAlive) trofeoWorker.Join(1800); } catch { }
            try { if (mainWorker != null && mainWorker.IsAlive) mainWorker.Join(1500); } catch { }
            if (tray != null) tray.Visible = false;
            try { LiveWallpaperEngine.Shutdown(); } catch { }
            Application.Exit();
        }

        static Icon CreateCyanIcon()
        {
            try
            {
                Icon embedded = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (embedded != null) return embedded;
            }
            catch { }
            using (var bmp = new Bitmap(16, 16))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(4, 18, 24));
                using (var pen = new Pen(Color.FromArgb(0, 255, 255), 2f))
                    g.DrawRectangle(pen, 1, 1, 13, 13);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        static string ModeLabel(ScreenMode m)
        {
            if (m == ScreenMode.Gaming) return "Gaming FPS";
            if (m == ScreenMode.Music) return "Music + Visualizer";
            if (m == ScreenMode.Vitals) return "Core Vitals";
            if (m == ScreenMode.AlbumArt) return "Album Art";
            if (m == ScreenMode.GamingThermals) return "Gaming Thermals";
            if (m == ScreenMode.PureWallpaper) return "Pure Wallpaper";
            if (m == ScreenMode.ClockOnly) return "Clock & Weather";
            return "System Dashboard";
        }

        ScreenMode ResolveTrofeoScreenMode(ScreenMode autoBase, out bool screenOff)
        {
            screenOff = false;
            if (!cfg.IsSplitMode) return autoBase;
            string m = (cfg.TrofeoMode ?? "auto").ToLowerInvariant();
            if (m == "off") { screenOff = true; return ScreenMode.Dashboard; }
            if (m == "dashboard") return ScreenMode.Dashboard;
            if (m == "music") return ScreenMode.Music;
            if (m == "gaming") return ScreenMode.Gaming;
            if (m == "wallpaper") return ScreenMode.PureWallpaper;
            if (m == "clock") return ScreenMode.ClockOnly;
            // Split Mode Auto: Clock & Weather when idle (Lovingcool already shows Core Vitals)
            if (autoBase == ScreenMode.Dashboard) return ScreenMode.ClockOnly;
            return autoBase;
        }

        ScreenMode ResolveLovingScreenMode(ScreenMode autoBase, out bool screenOff)
        {
            screenOff = false;
            if (!cfg.IsSplitMode) return autoBase;
            string m = (cfg.LovingMode ?? "auto").ToLowerInvariant();
            if (m == "off") { screenOff = true; return ScreenMode.Dashboard; }
            if (m == "vitals") return ScreenMode.Vitals;
            if (m == "album") return ScreenMode.AlbumArt;
            if (m == "thermals") return ScreenMode.GamingThermals;
            if (m == "dashboard") return ScreenMode.Dashboard;
            if (m == "music") return ScreenMode.Music;
            if (m == "gaming") return ScreenMode.Gaming;
            if (m == "wallpaper") return ScreenMode.PureWallpaper;
            if (m == "clock") return ScreenMode.ClockOnly;
            // Smart Complementary Split Auto-Pairing
            if (autoBase == ScreenMode.Gaming) return ScreenMode.GamingThermals;
            if (autoBase == ScreenMode.Music) return ScreenMode.AlbumArt;
            return ScreenMode.Vitals;
        }

        static void TryRestartTrofeoUsbDevice()
        {
            try
            {
                // Find the VID_0416 PID_5408/5409 instance ID via pnputil and soft-restart it (requires elevated NullHUD)
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -WindowStyle Hidden -Command \"Get-PnpDevice -Status OK | Where-Object { $_.InstanceId -match 'USB\\\\VID_0416&PID_540[89]' } | ForEach-Object { pnputil /restart-device $_.InstanceId }\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(8000);
                }
                NullLog.Write("TrofeoWinUsbDriver: Issued automatic USB device restart after err=121");
            }
            catch { }
        }

        void RunTrofeoLoop()
        {
            using (var trofeo = new TrofeoWinUsbDriver())
            {
                ScreenMode? lastMode = null;
                bool? lastOff = null;
                Bitmap blackFrame = null;
                Bitmap lastSent = null;
                Bitmap fadeFrom = null;
                DateTime fadeStart = DateTime.MinValue;
                const double FadeMs = 450.0;
                int failCount = 0;

                try
                {
                    while (!stopping)
                    {
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            if (reconnectRequested && trofeo.IsConnected)
                            {
                                trofeo.Disconnect();
                                reconnectRequested = false;
                            }

                            if (!trofeo.IsConnected)
                            {
                                trofeoStatusText = "Connecting...";
                                if (!trofeo.Connect())
                                {
                                    failCount++;
                                    trofeoStatusText = trofeo.LastError ?? "Not connected";
                                    if (failCount == 2 && trofeo.LastError != null && trofeo.LastError.IndexOf("err=121", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        trofeoStatusText = "Resetting USB...";
                                        TryRestartTrofeoUsbDevice();
                                        trofeoWakeEvent.WaitOne(2000);
                                        continue;
                                    }
                                    trofeoWakeEvent.WaitOne(Math.Min(5000, 1500 + failCount * 500));
                                    continue;
                                }
                                failCount = 0;
                            }

                            HardwareSensors s;
                            MediaReader m;
                            WasapiCava a;
                            lock (sharedStateLock)
                            {
                                s = sharedSensors;
                                m = sharedMedia;
                                a = sharedAudio;
                            }
                            if (s == null || m == null || a == null)
                            {
                                trofeoWakeEvent.WaitOne(100);
                                continue;
                            }

                            bool splitOff;
                            ScreenMode mode = ResolveTrofeoScreenMode(currentActiveMode, out splitOff);
                            bool isOff = currentEffectiveOff || splitOff;

                            trofeoStatusText = isOff
                                ? string.Format("WinUSB ({0}x{1}) · {2}", trofeo.Width, trofeo.Height,
                                    (manualScreenOff || splitOff) ? "Screen Off" : "Monitor Sleep")
                                : string.Format("WinUSB ({0}x{1}) · {2}", trofeo.Width, trofeo.Height, ModeLabel(mode));

                            bool stateChanged = (lastOff.HasValue && isOff != lastOff.Value) ||
                                                (!isOff && lastMode.HasValue && mode != lastMode.Value);
                            if (stateChanged && lastSent != null)
                            {
                                if (fadeFrom != null) fadeFrom.Dispose();
                                fadeFrom = lastSent;
                                lastSent = null;
                                fadeStart = DateTime.UtcNow;
                            }

                            if (blackFrame == null || blackFrame.Width != trofeo.Width || blackFrame.Height != trofeo.Height)
                            {
                                if (blackFrame != null) blackFrame.Dispose();
                                blackFrame = new Bitmap(trofeo.Width, trofeo.Height, PixelFormat.Format24bppRgb);
                                using (var bg = Graphics.FromImage(blackFrame)) bg.Clear(Color.Black);
                            }

                            Bitmap finalFrame = isOff
                                ? new Bitmap(blackFrame)
                                : Renderer.RenderWideFrame(trofeo.Width, trofeo.Height, cfg, s, m, a, mode);
                            try
                            {
                                if (fadeFrom != null)
                                {
                                    double elapsedMs = (DateTime.UtcNow - fadeStart).TotalMilliseconds;
                                    if (elapsedMs >= FadeMs)
                                    {
                                        fadeFrom.Dispose();
                                        fadeFrom = null;
                                    }
                                    else
                                    {
                                        float t = (float)Math.Max(0.0, Math.Min(1.0, elapsedMs / FadeMs));
                                        Bitmap blended = Renderer.BlendFrames(fadeFrom, finalFrame, t);
                                        finalFrame.Dispose();
                                        finalFrame = blended;
                                    }
                                }

                                bool trofeoFast = !isOff && (mode == ScreenMode.Music || mode == ScreenMode.Gaming || mode == ScreenMode.PureWallpaper);
                                if (trofeo.SendFrame(finalFrame, cfg.TrofeoRotate, trofeoFast, fadeFrom == null))
                                {
                                    if (lastSent != null) lastSent.Dispose();
                                    lastSent = finalFrame;
                                    finalFrame = null;
                                    lastOff = isOff;
                                    if (!isOff) lastMode = mode;
                                }
                                else
                                {
                                    trofeoStatusText = trofeo.LastError ?? "Send error";
                                    trofeoWakeEvent.WaitOne(1500);
                                    continue;
                                }
                            }
                            finally
                            {
                                if (finalFrame != null) finalFrame.Dispose();
                            }

                            // Keepalive on LY panels (~1 FPS when off so panel never reverts to Thermalright boot logo)
                            int targetFps = fadeFrom != null
                                ? Math.Max(22, cfg.ActiveFps)
                                : (isOff ? 1 : (mode != ScreenMode.Dashboard ? Math.Max(18, cfg.ActiveFps) : Math.Max(8, cfg.IdleFps)));
                            int frameMs = 1000 / Math.Max(1, targetFps);
                            int sleep = frameMs - (int)sw.ElapsedMilliseconds;
                            if (sleep > 4) trofeoWakeEvent.WaitOne(sleep);
                        }
                        catch (Exception ex)
                        {
                            trofeoStatusText = "Error: " + ex.Message;
                            trofeo.Disconnect();
                            trofeoWakeEvent.WaitOne(2000);
                        }
                    }
                }
                finally
                {
                    if (blackFrame != null) blackFrame.Dispose();
                    if (lastSent != null) lastSent.Dispose();
                    if (fadeFrom != null) fadeFrom.Dispose();
                }
            }
        }

        void RunMainLoop()
        {
            using (var sensors = new HardwareSensors())
            using (var media = new MediaReader())
            using (var audio = new WasapiCava(64))
            using (var driver = new SerialDriver())
            {
                lock (sharedStateLock)
                {
                    sharedSensors = sensors;
                    sharedMedia = media;
                    sharedAudio = audio;
                }

                DateTime lastStatusFile = DateTime.MinValue;
                DateTime lastAudioActive = DateTime.MinValue;
                DateTime gpuBusySince = DateTime.MinValue;
                DateTime lastGamingActive = DateTime.MinValue;
                ScreenMode? lastRenderedMode = null;
                bool? lastOffState = null;
                Bitmap blackFrame = null;
                Bitmap lastSentFrame = null;
                Bitmap fadeFromFrame = null;
                DateTime fadeStartUtc = DateTime.MinValue;
                const double FadeDurationMs = 500.0;

                var mediaThread = new Thread(() =>
                {
                    while (!stopping)
                    {
                        bool prevPlaying = media.IsPlaying;
                        media.Update();
                        if (media.IsPlaying != prevPlaying || media.MediaChangedWake)
                        {
                            media.MediaChangedWake = false;
                            wakeEvent.Set();
                            trofeoWakeEvent.Set();
                        }
                        Thread.Sleep(250);
                    }
                }) { IsBackground = true, Name = "MediaPoller" };
                mediaThread.SetApartmentState(ApartmentState.MTA);
                mediaThread.Start();

                var sensorThread = new Thread(() =>
                {
                    while (!stopping)
                    {
                        try
                        {
                            sensors.Update();
                            sensors.Weather.TriggerIfNeeded(cfg.WeatherCity);
                        }
                        catch { }
                        Thread.Sleep(1000);
                    }
                }) { IsBackground = true, Name = "SensorPoller" };
                sensorThread.SetApartmentState(ApartmentState.MTA);
                sensorThread.Start();

                var audioThread = new Thread(() =>
                {
                    while (!stopping)
                    {
                        try
                        {
                            if (!currentEffectiveOff)
                                audio.Update();
                        }
                        catch { }
                        Thread.Sleep(currentEffectiveOff ? 150 : 16);
                    }
                }) { IsBackground = true, Name = "AudioPoller" };
                audioThread.SetApartmentState(ApartmentState.MTA);
                audioThread.Start();

                try
                {
                    while (!stopping)
                    {
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            if ((DateTime.UtcNow - lastConfCheck).TotalSeconds >= 0.5)
                            {
                                lastConfCheck = DateTime.UtcNow;
                                if (File.Exists(cfg.ConfPath))
                                {
                                    DateTime wt = File.GetLastWriteTimeUtc(cfg.ConfPath);
                                    if (wt != lastConfWrite)
                                    {
                                        lastConfWrite = wt;
                                        Config reloaded = Config.Load(cfg.ConfPath);
                                        cfg.Mode = reloaded.Mode == "off" ? "auto" : reloaded.Mode;
                                        cfg.Rotate = reloaded.Rotate;
                                        cfg.TrofeoRotate = reloaded.TrofeoRotate;
                                        cfg.ActiveFps = reloaded.ActiveFps;
                                        cfg.IdleFps = reloaded.IdleFps;
                                        cfg.ThemeColor = reloaded.ThemeColor;
                                        cfg.Brightness = reloaded.Brightness;
                                        cfg.GamingScreen = reloaded.GamingScreen;
                                        cfg.GamingGpuPercent = reloaded.GamingGpuPercent;
                                        cfg.GamingDelaySec = reloaded.GamingDelaySec;
                                        cfg.GamingHoldSec = reloaded.GamingHoldSec;
                                        cfg.ClockFormat = reloaded.ClockFormat;
                                        cfg.WeatherCity = reloaded.WeatherCity;
                                        cfg.SyncMonitorSleep = reloaded.SyncMonitorSleep;
                                        cfg.OpenRgbSync = reloaded.OpenRgbSync;
                                        cfg.OpenRgbProfile = reloaded.OpenRgbProfile;
                                        cfg.OpenRgbOffProfile = reloaded.OpenRgbOffProfile;
                                        cfg.Wallpaper = reloaded.Wallpaper;
                                        cfg.WallpaperOpacity = reloaded.WallpaperOpacity;
                                        cfg.DisplayLayout = reloaded.DisplayLayout;
                                        cfg.TrofeoMode = reloaded.TrofeoMode;
                                        cfg.LovingMode = reloaded.LovingMode;
                                        cfg.TrofeoWallpaper = reloaded.TrofeoWallpaper;
                                        cfg.TrofeoOpacity = reloaded.TrofeoOpacity;
                                        cfg.LovingWallpaper = reloaded.LovingWallpaper;
                                        cfg.LovingOpacity = reloaded.LovingOpacity;
                                        cfg.MusicWallpaper = reloaded.MusicWallpaper;
                                        cfg.RgbFanSpeed = reloaded.RgbFanSpeed;
                                        cfg.RgbCableSpeed = reloaded.RgbCableSpeed;
                                        UpdateSleepState();
                                        trofeoWakeEvent.Set();
                                    }
                                }
                            }

                            DateTime now = DateTime.UtcNow;
                            bool isOff = IsEffectiveOff;
                            currentEffectiveOff = isOff;

                            bool isGaming = false;
                            if (!isOff)
                            {
                                if (sensors.IsGameProcessActive)
                                {
                                    lastGamingActive = now;
                                    isGaming = cfg.GamingScreen;
                                }
                                else
                                {
                                    gpuBusySince = DateTime.MinValue;
                                }
                            }
                            else
                            {
                                gpuBusySince = DateTime.MinValue;
                            }

                            bool isMusic = false;
                            if (!isOff)
                            {
                                if (audio.PeakLevel > 0.001f) lastAudioActive = now;
                                bool soundActive = audio.PeakLevel > 0.001f || (now - lastAudioActive).TotalSeconds < 0.8;
                                isMusic = soundActive && media.IsPlaying && media.IsMusicSource && !string.IsNullOrWhiteSpace(media.Title);
                            }

                            ScreenMode autoBaseMode = ScreenMode.Dashboard;
                            if (!isOff)
                            {
                                if (!cfg.IsSplitMode && cfg.Mode == "gaming") autoBaseMode = ScreenMode.Gaming;
                                else if (!cfg.IsSplitMode && cfg.Mode == "music") autoBaseMode = ScreenMode.Music;
                                else if (!cfg.IsSplitMode && cfg.Mode == "dashboard") autoBaseMode = ScreenMode.Dashboard;
                                else
                                {
                                    if (isGaming) autoBaseMode = ScreenMode.Gaming;
                                    else if (isMusic) autoBaseMode = ScreenMode.Music;
                                    else autoBaseMode = ScreenMode.Dashboard;
                                }
                            }

                            if (autoBaseMode != currentActiveMode)
                            {
                                currentActiveMode = autoBaseMode;
                                trofeoWakeEvent.Set();
                            }

                            bool lovingSplitOff;
                            ScreenMode activeMode = ResolveLovingScreenMode(autoBaseMode, out lovingSplitOff);
                            bool lovingOff = isOff || lovingSplitOff;

                            if (reconnectRequested && driver.IsConnected)
                            {
                                driver.Disconnect(false);
                            }

                            if (!driver.IsConnected)
                            {
                                lovingStatusText = "Connecting...";
                                if (!driver.Connect(cfg.Port))
                                {
                                    lovingStatusText = driver.LastError ?? "Not connected";
                                    UpdateSnapshot(sensors, media, isOff);
                                    wakeEvent.WaitOne(1000);
                                    continue;
                                }
                            }

                            lovingStatusText = lovingOff
                                ? string.Format("{0} ({1}x{2}) · {3}", driver.PortName, driver.Width, driver.Height,
                                    (manualScreenOff || lovingSplitOff) ? "Screen Off" : "Monitor Sleep")
                                : string.Format("{0} ({1}x{2}) · {3}", driver.PortName, driver.Width, driver.Height, ModeLabel(activeMode));

                            UpdateSnapshot(sensors, media, isOff);

                            int rot = cfg.Rotate >= 0 ? cfg.Rotate : driver.DefaultRotate;
                            bool stateChanged = (lastOffState.HasValue && lovingOff != lastOffState.Value) ||
                                                (!lovingOff && lastRenderedMode.HasValue && activeMode != lastRenderedMode.Value);
                            if (stateChanged && lastSentFrame != null)
                            {
                                if (fadeFromFrame != null) fadeFromFrame.Dispose();
                                fadeFromFrame = lastSentFrame;
                                lastSentFrame = null;
                                fadeStartUtc = DateTime.UtcNow;
                            }

                            if (blackFrame == null || blackFrame.Width != driver.Width || blackFrame.Height != driver.Height)
                            {
                                if (blackFrame != null) blackFrame.Dispose();
                                blackFrame = new Bitmap(driver.Width, driver.Height, PixelFormat.Format24bppRgb);
                                using (var bg = Graphics.FromImage(blackFrame)) bg.Clear(Color.Black);
                            }

                            Bitmap finalFrame = lovingOff
                                ? new Bitmap(blackFrame)
                                : Renderer.RenderFrame(driver.Width, driver.Height, cfg, sensors, media, audio, activeMode);
                            try
                            {
                                if (fadeFromFrame != null)
                                {
                                    double elapsedMs = (DateTime.UtcNow - fadeStartUtc).TotalMilliseconds;
                                    if (elapsedMs >= FadeDurationMs)
                                    {
                                        fadeFromFrame.Dispose();
                                        fadeFromFrame = null;
                                    }
                                    else
                                    {
                                        float t = (float)Math.Max(0.0, Math.Min(1.0, elapsedMs / FadeDurationMs));
                                        Bitmap blended = Renderer.BlendFrames(fadeFromFrame, finalFrame, t);
                                        finalFrame.Dispose();
                                        finalFrame = blended;
                                    }
                                }

                                bool fastSerial = !lovingOff && (activeMode == ScreenMode.Music || activeMode == ScreenMode.Gaming || activeMode == ScreenMode.PureWallpaper);
                                driver.SendFrame(finalFrame, rot, fastSerial);
                                if (lastSentFrame != null) lastSentFrame.Dispose();
                                lastSentFrame = finalFrame;
                                finalFrame = null;
                                lastOffState = lovingOff;
                                if (!lovingOff) lastRenderedMode = activeMode;
                            }
                            finally
                            {
                                if (finalFrame != null) finalFrame.Dispose();
                            }

                            if ((now - lastStatusFile).TotalSeconds >= 3.0)
                            {
                                lastStatusFile = now;
                                try
                                {
                                    string stText = string.Format(CultureInfo.InvariantCulture,
                                        "updated={0}\nmode={1}\ntrofeo={2}\nlovingcool={3}\npawnio={4}\netw={5} (ev={6}) [{19}]\nopenrgb={7}\ngame={8}\ngame_pid={9}\ncpu_load={10:0.0}\ncpu_temp={11:0.0}\ncpu_power={12:0.0}\ncpu_ghz={13:0.00}\ngpu_name={14}\ngpu_load={15:0.0}\ngpu_temp={16:0.0}\ngpu_power={17:0.0}\nfps={18:0}\n",
                                        DateTime.Now.ToString("s"), isOff ? "ScreenOff" : activeMode.ToString(),
                                        trofeoStatusText, lovingStatusText, sensors.PawnStatus, sensors.EtwStatus, sensors.EtwEventCount,
                                        OpenRgbPowerSync.LastStatus,
                                        sensors.GameTitle, sensors.ActiveGamePid,
                                        sensors.CpuLoad, sensors.CpuTemp, sensors.CpuPower, sensors.CpuGhz,
                                        sensors.GpuName, sensors.GpuLoad, sensors.GpuTemp, sensors.GpuPower, sensors.GameFps,
                                        sensors.EtwDebug);
                                    File.WriteAllText(AppPaths.StatusPath, stText);
                                }
                                catch { }
                            }

                            int targetFps = fadeFromFrame != null
                                ? Math.Max(25, cfg.ActiveFps)
                                : (isOff ? 1 : (activeMode != ScreenMode.Dashboard ? Math.Max(20, cfg.ActiveFps) : Math.Max(8, cfg.IdleFps)));
                            int frameMs = 1000 / Math.Max(1, targetFps);
                            int sleep = frameMs - (int)sw.ElapsedMilliseconds;
                            if (sleep > 5) wakeEvent.WaitOne(sleep);
                        }
                        catch (Exception ex)
                        {
                            lovingStatusText = "Error: " + ex.Message;
                            driver.Disconnect(false);
                            wakeEvent.WaitOne(2000);
                        }
                    }
                }
                finally
                {
                    lock (sharedStateLock)
                    {
                        sharedSensors = null;
                        sharedMedia = null;
                        sharedAudio = null;
                    }
                    if (blackFrame != null) blackFrame.Dispose();
                    if (lastSentFrame != null) lastSentFrame.Dispose();
                    if (fadeFromFrame != null) fadeFromFrame.Dispose();
                }
            }
        }

        void UpdateSnapshot(HardwareSensors s, MediaReader m, bool isOff)
        {
            string mediaLine = !string.IsNullOrEmpty(m.Title)
                ? (m.IsPlaying ? "Playing: " : "Paused: ") + m.Title + (string.IsNullOrEmpty(m.Artist) ? "" : " - " + m.Artist)
                : "None";
            string wt, wc, wd;
            s.Weather.GetSnapshot(out wt, out wc, out wd);

            var next = new TelemetrySnapshot
            {
                MasterStatus = isOff ? (manualScreenOff ? "Manual Screen Off" : "Monitor Sleep Synced") : "Active (" + cfg.Mode.ToUpperInvariant() + ")",
                TrofeoStatus = trofeoStatusText,
                LovingcoolStatus = lovingStatusText,
                CpuName = s.CpuName,
                CpuShortName = s.CpuShortName,
                CpuLoad = s.CpuLoad,
                CpuTemp = s.CpuTemp,
                CpuPower = s.CpuPower,
                CpuGhz = s.CpuGhz,
                GpuName = s.GpuName,
                GpuShortName = s.GpuShortName,
                GpuLoad = s.GpuLoad,
                WallpaperGpuLoad = s.WallpaperGpuLoad,
                EffectiveGpuLoad = s.EffectiveGameGpuLoad,
                GpuTemp = s.GpuTemp,
                GpuHotspot = s.GpuHotspot,
                GpuClockMHz = s.GpuClockMHz,
                GpuPower = s.GpuPower,
                RamUsedGb = s.RamUsedGb,
                RamTotalGb = s.RamTotalGb,
                RamPercent = s.RamPercent,
                NetDownKbps = s.NetDownKbps,
                NetUpKbps = s.NetUpKbps,
                DiskReadMbps = s.DiskReadMbps,
                DiskWriteMbps = s.DiskWriteMbps,
                WeatherSummary = wt + " " + wc,
                GameFps = s.GameFps,
                GameTitle = s.GameTitle,
                IsGameActive = s.IsGameProcessActive,
                MediaSummary = mediaLine,
                PawnStatus = s.PawnStatus,
                UpdatedAt = DateTime.Now
            };
            lock (snapLock) latestSnap = next;
        }

        public void Dispose()
        {
            stopping = true;
            manualScreenOff = false;
            wakeEvent.Set();
            trofeoWakeEvent.Set();
            if (uiTimer != null) uiTimer.Dispose();
            if (controlForm != null && !controlForm.IsDisposed) controlForm.Dispose();
            if (powerWatcher != null) powerWatcher.Dispose();
            if (showUiEvent != null) showUiEvent.Dispose();
            if (tray != null) tray.Dispose();
            if (trayIcon != null) trayIcon.Dispose();
            wakeEvent.Dispose();
            trofeoWakeEvent.Dispose();
        }
    }

    sealed class CyanDarkColorTable : ProfessionalColorTable
    {
        public override Color MenuItemSelected { get { return Color.FromArgb(14, 62, 78); } }
        public override Color MenuItemSelectedGradientBegin { get { return Color.FromArgb(14, 62, 78); } }
        public override Color MenuItemSelectedGradientEnd { get { return Color.FromArgb(10, 44, 58); } }
        public override Color MenuItemBorder { get { return Color.FromArgb(0, 220, 220); } }
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(6, 18, 26); } }
        public override Color ImageMarginGradientBegin { get { return Color.FromArgb(6, 18, 26); } }
        public override Color ImageMarginGradientMiddle { get { return Color.FromArgb(6, 18, 26); } }
        public override Color ImageMarginGradientEnd { get { return Color.FromArgb(6, 18, 26); } }
        public override Color MenuBorder { get { return Color.FromArgb(0, 170, 190); } }
        public override Color SeparatorDark { get { return Color.FromArgb(14, 70, 86); } }
    }

    sealed class CyanSlider : Control
    {
        static readonly Color TrackBg = Color.FromArgb(14, 44, 58);
        static readonly Color TrackBorder = Color.FromArgb(24, 96, 118);
        static readonly Color FillStart = Color.FromArgb(0, 175, 195);
        static readonly Color FillEnd = Color.FromArgb(0, 255, 255);
        static readonly Color ThumbFill = Color.FromArgb(230, 255, 255);

        int minimum;
        int maximum = 100;
        int value = 100;
        bool dragging;
        bool hovering;

        public int Minimum { get { return minimum; } set { minimum = value; if (this.value < minimum) this.value = minimum; Invalidate(); } }
        public int Maximum { get { return maximum; } set { maximum = value; if (this.value > maximum) this.value = maximum; Invalidate(); } }
        public int Value
        {
            get { return value; }
            set
            {
                int clamped = Math.Max(minimum, Math.Min(maximum, value));
                if (this.value != clamped)
                {
                    this.value = clamped;
                    Invalidate();
                }
            }
        }
        public bool IsDragging { get { return dragging; } }

        public event EventHandler ValueChanged;
        public event EventHandler ValueCommitted;

        public CyanSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = 24;
        }

        void UpdateFromX(int x, bool commit)
        {
            const int pad = 9;
            int trackW = Math.Max(1, Width - pad * 2);
            double ratio = Math.Max(0.0, Math.Min(1.0, (x - pad) / (double)trackW));
            int nv = minimum + (int)Math.Round(ratio * (maximum - minimum));
            if (nv != value)
            {
                value = nv;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
            if (commit && ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                Capture = true;
                UpdateFromX(e.X, false);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) UpdateFromX(e.X, false);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging && e.Button == MouseButtons.Left)
            {
                dragging = false;
                Capture = false;
                UpdateFromX(e.X, true);
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int step = e.Delta > 0 ? 5 : -5;
            int nv = Math.Max(minimum, Math.Min(maximum, value + step));
            if (nv != value)
            {
                value = nv;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                if (ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(9, 24, 34));

            const int pad = 9;
            const int railH = 6;
            int trackW = Math.Max(10, Width - pad * 2);
            int railY = (Height - railH) / 2;
            float ratio = maximum > minimum ? (float)(value - minimum) / (maximum - minimum) : 0f;
            int fillW = (int)Math.Round(trackW * ratio);
            int thumbX = pad + fillW;
            int thumbR = (dragging || hovering) ? 7 : 6;

            using (var railPath = MakePill(pad, railY, trackW, railH))
            using (var railBr = new SolidBrush(TrackBg))
            using (var railPen = new Pen(TrackBorder, 1f))
            {
                g.FillPath(railBr, railPath);
                g.DrawPath(railPen, railPath);
            }

            if (fillW > 2)
            {
                using (var fillPath = MakePill(pad, railY, fillW, railH))
                using (var fillBr = new LinearGradientBrush(new Rectangle(pad, railY, Math.Max(4, trackW), railH), FillStart, FillEnd, 0f))
                    g.FillPath(fillBr, fillPath);
            }

            if (dragging || hovering)
            {
                using (var glow = new SolidBrush(Color.FromArgb(55, 0, 255, 255)))
                    g.FillEllipse(glow, thumbX - thumbR - 3, Height / 2 - thumbR - 3, (thumbR + 3) * 2, (thumbR + 3) * 2);
            }
            using (var tBr = new SolidBrush(ThumbFill))
            using (var tPen = new Pen(FillEnd, 1.8f))
            {
                g.FillEllipse(tBr, thumbX - thumbR, Height / 2 - thumbR, thumbR * 2, thumbR * 2);
                g.DrawEllipse(tPen, thumbX - thumbR, Height / 2 - thumbR, thumbR * 2, thumbR * 2);
            }
        }

        static GraphicsPath MakePill(int x, int y, int w, int h)
        {
            var gp = new GraphicsPath();
            int d = Math.Min(h, w);
            if (d <= 1) { gp.AddRectangle(new Rectangle(x, y, Math.Max(1, w), Math.Max(1, h))); return gp; }
            gp.AddArc(x, y, d, d, 90, 180);
            gp.AddArc(x + w - d, y, d, d, 270, 180);
            gp.CloseFigure();
            return gp;
        }
    }

    sealed class ControlCenterForm : Form
    {
        static readonly Color BgDark = Color.FromArgb(4, 12, 18);
        static readonly Color CardBg = Color.FromArgb(9, 24, 34);
        static readonly Color CardBorder = Color.FromArgb(16, 88, 108);
        static readonly Color Cyan = Color.FromArgb(0, 255, 255);
        static readonly Color Ice = Color.FromArgb(228, 252, 255);
        static readonly Color DimText = Color.FromArgb(132, 188, 200);

        readonly TrayApp app;
        readonly System.Windows.Forms.Timer refreshTimer;
        readonly Panel headerPanel;
        readonly Panel bodyPanel;
        readonly Panel footerPanel;

        readonly Label lblTitle;
        readonly Label lblSubtitle;
        readonly Label lblHeaderBadge;

        readonly Panel cardTrofeo;
        readonly Panel cardLoving;
        readonly Panel cardTel;
        readonly Panel cardMode;
        readonly Panel cardCfg;
        readonly Panel cardWp;

        readonly Label lblTrofeoInfo;
        readonly Label lblLovingInfo;
        readonly Label lblTelemetry;

        readonly Label lblTrofeoRot;
        readonly ComboBox cmbTrofeoRotate;
        readonly Label lblLovingRot;
        readonly ComboBox cmbRotate;
        readonly Label lblBright;
        readonly CyanSlider sldBrightness;
        readonly Label lblBrightnessVal;
        readonly Label lblFps;
        readonly Label lblIdle;
        readonly NumericUpDown numIdleFps;
        readonly Label lblActive;
        readonly NumericUpDown numActiveFps;
        readonly Button btnApplyFps;
        readonly Label lblWeather;
        readonly TextBox txtWeatherCity;
        readonly Button btnSetCity;
        readonly CheckBox chkSleepSync;

        readonly Label lblWpBg;
        readonly ComboBox cmbWallpaper;
        readonly Button btnAddWp;
        readonly Button btnDefaultWp;
        readonly Button btnWpFolder;
        readonly Label lblWpOp;
        readonly CyanSlider sldWpOpacity;
        readonly Label lblWpOpacityVal;
        readonly Label lblWpHint;

        // Split Mode controls
        readonly Button btnLayoutDup;
        readonly Button btnLayoutSplit;
        readonly Label lblSplitTrofeoMode;
        readonly ComboBox cmbSplitTrofeoMode;
        readonly Label lblSplitLovingMode;
        readonly ComboBox cmbSplitLovingMode;
        readonly Label lblSplitTrofeoWp;
        readonly ComboBox cmbSplitTrofeoWp;
        readonly CyanSlider sldSplitTrofeoOp;
        readonly Label lblSplitTrofeoOpVal;
        readonly Label lblSplitLovingWp;
        readonly ComboBox cmbSplitLovingWp;
        readonly CyanSlider sldSplitLovingOp;
        readonly Label lblSplitLovingOpVal;
        readonly Label lblMusicWp;
        readonly ComboBox cmbMusicWp;
        readonly List<string> musicWallpaperValues = new List<string>();

        readonly Button btnReconnect;
        readonly Button btnOpenDir;
        readonly Button btnHide;
        readonly Button btnExit;

        readonly List<string> wallpaperValues = new List<string>();
        readonly Button[] modeButtons = new Button[5];
        readonly string[] modeKeys = { "auto", "dashboard", "music", "gaming", "off" };
        readonly string[] trofeoSplitKeys = { "auto", "dashboard", "music", "gaming", "wallpaper", "clock", "off" };
        readonly string[] lovingSplitKeys = { "auto", "vitals", "album", "thermals", "dashboard", "music", "gaming", "wallpaper", "clock", "off" };
        bool allowRealClose;
        bool suppressEvents;
        bool lastLayoutWasSplit;

        public ControlCenterForm(TrayApp app)
        {
            this.app = app;
            Text = "NullHUD — Control Center";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Size = new Size(780, 770);
            MinimumSize = new Size(460, 360);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = BgDark;
            ForeColor = Ice;
            Font = new Font("Segoe UI", 9.5f);

            // Top sticky header
            headerPanel = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = BgDark };
            lblTitle = AddLabel(headerPanel, "NULLHUD CONTROL CENTER", 14f, FontStyle.Bold, Cyan, 18, 12, 420, 26);
            lblSubtitle = AddLabel(headerPanel, "Native Dual-Display Engine · Thermalright 1920\u00d7462 WinUSB · Lovingcool 480\u00d7480 Serial", 8.5f, FontStyle.Regular, DimText, 19, 39, 500, 18);
            lblHeaderBadge = AddLabel(headerPanel, "ACTIVE", 9f, FontStyle.Bold, BgDark, 540, 18, 180, 28);
            lblHeaderBadge.BackColor = Cyan;
            lblHeaderBadge.TextAlign = ContentAlignment.MiddleCenter;

            // Bottom sticky footer
            footerPanel = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = BgDark };
            footerPanel.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(40, CardBorder), 1f))
                    e.Graphics.DrawLine(pen, 18, 0, footerPanel.Width - 18, 0);
            };
            btnReconnect = MakeButton("Reconnect Displays", 18, 10, 148, 32, (s, e) => { app.RequestReconnect(); RefreshUi(); });
            btnOpenDir = MakeButton("Open NullHUD Folder", 174, 10, 152, 32, (s, e) =>
            {
                try { Process.Start("explorer.exe", "\"" + AppPaths.AppDir + "\""); } catch { }
            });
            btnHide = MakeButton("Hide to Tray", 482, 10, 110, 32, (s, e) => Hide());
            btnExit = MakeButton("Exit All", 600, 10, 96, 32, (s, e) => app.ExitAll());
            btnExit.ForeColor = Color.FromArgb(255, 130, 140);
            footerPanel.Controls.AddRange(new Control[] { btnReconnect, btnOpenDir, btnHide, btnExit });

            // Scrollable responsive body
            bodyPanel = new Panel { Dock = DockStyle.Fill, BackColor = BgDark, AutoScroll = true };
            Controls.Add(bodyPanel);
            Controls.Add(footerPanel);
            Controls.Add(headerPanel);

            // Cards
            cardTrofeo = AddCard(bodyPanel, "THERMALRIGHT TROFEO · 1920\u00d7462 WINUSB");
            lblTrofeoInfo = AddLabel(cardTrofeo, "Starting...", 9f, FontStyle.Regular, Ice, 12, 30, 320, 74);

            cardLoving = AddCard(bodyPanel, "LOVINGCOOL AIO · 480\u00d7480 SERIAL");
            lblLovingInfo = AddLabel(cardLoving, "Starting...", 9f, FontStyle.Regular, Ice, 12, 30, 320, 74);

            cardTel = AddCard(bodyPanel, "LIVE HARDWARE TELEMETRY");
            lblTelemetry = AddLabel(cardTel, "Sampling sensors...", 9f, FontStyle.Regular, Ice, 12, 30, 678, 72);

            cardMode = AddCard(bodyPanel, "DISPLAY LAYOUT & SCREEN MODE");
            btnLayoutDup = MakeButton("Duplicate Mode (Synced)", 12, 30, 180, 28, (s, e) =>
            {
                app.SetDisplayLayout("duplicate");
                LayoutAll();
                RefreshUi();
            });
            btnLayoutSplit = MakeButton("Split Mode (Independent)", 198, 30, 180, 28, (s, e) =>
            {
                app.SetDisplayLayout("split");
                LayoutAll();
                RefreshUi();
            });
            cardMode.Controls.AddRange(new Control[] { btnLayoutDup, btnLayoutSplit });

            string[] labels = { "Auto Switch", "Dashboard", "Music + Vis", "Gaming Tele", "Screen Off" };
            for (int i = 0; i < 5; i++)
            {
                string key = modeKeys[i];
                var b = MakeButton(labels[i], 12, 66, 120, 32, (s, e) =>
                {
                    if (key == "off") app.SetManualScreenOff(true);
                    else app.SetMasterMode(key);
                    RefreshUi();
                });
                cardMode.Controls.Add(b);
                modeButtons[i] = b;
            }

            lblSplitTrofeoMode = AddLabel(cardMode, "Thermalright (Wide)", 9f, FontStyle.Regular, DimText, 12, 68, 124, 22);
            cmbSplitTrofeoMode = MakeCombo(new object[]
            {
                "Auto Split (Clock / Music / FPS)",
                "System Dashboard",
                "Music + Visualizer",
                "Gaming FPS + Graph",
                "Pure Wallpaper",
                "Clock & Weather",
                "Screen Off"
            });
            cmbSplitTrofeoMode.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents && cmbSplitTrofeoMode.SelectedIndex >= 0 && cmbSplitTrofeoMode.SelectedIndex < trofeoSplitKeys.Length)
                    app.SetTrofeoMode(trofeoSplitKeys[cmbSplitTrofeoMode.SelectedIndex]);
            };

            lblSplitLovingMode = AddLabel(cardMode, "Lovingcool (Pump)", 9f, FontStyle.Regular, DimText, 360, 68, 124, 22);
            cmbSplitLovingMode = MakeCombo(new object[]
            {
                "Auto Split (Vitals / Art / Thermals)",
                "Core Vitals (Temps + Load)",
                "Album Art Showcase",
                "Gaming Thermals & Power",
                "System Dashboard",
                "Music + Visualizer",
                "Gaming Telemetry",
                "Pure Wallpaper",
                "Clock & Weather",
                "Screen Off"
            });
            cmbSplitLovingMode.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents && cmbSplitLovingMode.SelectedIndex >= 0 && cmbSplitLovingMode.SelectedIndex < lovingSplitKeys.Length)
                    app.SetLovingMode(lovingSplitKeys[cmbSplitLovingMode.SelectedIndex]);
            };
            cardMode.Controls.AddRange(new Control[] { cmbSplitTrofeoMode, cmbSplitLovingMode });

            // Display & Engine Settings
            cardCfg = AddCard(bodyPanel, "DISPLAY & ENGINE SETTINGS");
            lblTrofeoRot = AddLabel(cardCfg, "Trofeo Rotation", 9f, FontStyle.Regular, DimText, 12, 34, 124, 22);
            cmbTrofeoRotate = MakeCombo(new object[] { "180\u00b0 (Standard)", "0\u00b0 (Inverted)" });
            cmbTrofeoRotate.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents) app.SetTrofeoRotate(cmbTrofeoRotate.SelectedIndex == 1 ? 0 : 180);
            };
            cardCfg.Controls.Add(cmbTrofeoRotate);

            lblLovingRot = AddLabel(cardCfg, "Lovingcool Rotate", 9f, FontStyle.Regular, DimText, 360, 34, 124, 22);
            cmbRotate = MakeCombo(new object[] { "Auto (Device Default)", "0\u00b0", "90\u00b0", "180\u00b0", "270\u00b0" });
            cmbRotate.SelectedIndexChanged += (s, e) =>
            {
                if (suppressEvents) return;
                int[] rots = { -1, 0, 90, 180, 270 };
                if (cmbRotate.SelectedIndex >= 0 && cmbRotate.SelectedIndex < rots.Length)
                    app.SetRotate(rots[cmbRotate.SelectedIndex]);
            };
            cardCfg.Controls.Add(cmbRotate);

            lblBright = AddLabel(cardCfg, "Master Brightness", 9f, FontStyle.Regular, DimText, 12, 70, 124, 22);
            sldBrightness = new CyanSlider { Minimum = 10, Maximum = 100, Value = 100, Height = 24 };
            lblBrightnessVal = AddLabel(cardCfg, "100%", 9.5f, FontStyle.Bold, Cyan, 294, 70, 46, 22);
            lblBrightnessVal.TextAlign = ContentAlignment.MiddleRight;
            sldBrightness.ValueChanged += (s, e) => { lblBrightnessVal.Text = sldBrightness.Value + "%"; };
            sldBrightness.ValueCommitted += (s, e) => { if (!suppressEvents) app.SetMasterBrightness(sldBrightness.Value); };
            cardCfg.Controls.Add(sldBrightness);

            lblFps = AddLabel(cardCfg, "Synced FPS", 9f, FontStyle.Regular, DimText, 360, 70, 76, 22);
            lblIdle = AddLabel(cardCfg, "Idle", 8.5f, FontStyle.Regular, DimText, 440, 71, 28, 20);
            numIdleFps = MakeNumeric(470, 68, 50, 1, 30);
            lblActive = AddLabel(cardCfg, "Active", 8.5f, FontStyle.Regular, DimText, 526, 71, 40, 20);
            numActiveFps = MakeNumeric(568, 68, 50, 5, 60);
            btnApplyFps = MakeButton("Apply", 624, 67, 56, 25, (s, e) =>
            {
                app.SetSyncedFps((int)numIdleFps.Value, (int)numActiveFps.Value);
                RefreshUi();
            });
            cardCfg.Controls.AddRange(new Control[] { numIdleFps, numActiveFps, btnApplyFps });

            lblWeather = AddLabel(cardCfg, "Weather City", 9f, FontStyle.Regular, DimText, 12, 106, 124, 22);
            txtWeatherCity = new TextBox
            {
                BackColor = BgDark,
                ForeColor = Ice,
                BorderStyle = BorderStyle.FixedSingle,
                Height = 24
            };
            btnSetCity = MakeButton("Save", 280, 104, 58, 25, (s, e) =>
            {
                app.SetWeatherCity(txtWeatherCity.Text);
                RefreshUi();
            });
            cardCfg.Controls.AddRange(new Control[] { txtWeatherCity, btnSetCity });

            chkSleepSync = new CheckBox
            {
                Text = "Auto turn off both displays when main monitor turns off (Twinkle Tray / Sleep)",
                ForeColor = Ice,
                BackColor = CardBg,
                FlatStyle = FlatStyle.Flat,
                AutoSize = false
            };
            chkSleepSync.CheckedChanged += (s, e) =>
            {
                if (!suppressEvents) app.SetSyncMonitorSleep(chkSleepSync.Checked);
            };
            cardCfg.Controls.Add(chkSleepSync);

            // Live Wallpaper Card
            cardWp = AddCard(bodyPanel, "LIVE WALLPAPER (MATRIX DEFAULT OR CUSTOM GIF / MP4 / IMAGE)");
            lblWpBg = AddLabel(cardWp, "Background", 9f, FontStyle.Regular, DimText, 12, 34, 86, 22);
            cmbWallpaper = MakeCombo(new object[0]);
            cmbWallpaper.SelectedIndexChanged += (s, e) =>
            {
                if (suppressEvents) return;
                int idx = cmbWallpaper.SelectedIndex;
                if (idx >= 0 && idx < wallpaperValues.Count)
                {
                    app.SetWallpaper(wallpaperValues[idx]);
                    RefreshUi();
                }
            };
            cardWp.Controls.Add(cmbWallpaper);

            btnAddWp = MakeButton("Add Custom...", 384, 31, 104, 27, (s, e) => BrowseAndAddWallpaper());
            btnDefaultWp = MakeButton("Default Matrix", 494, 31, 106, 27, (s, e) =>
            {
                if (app.cfg.IsSplitMode)
                {
                    app.SetTrofeoWallpaper("matrix");
                    app.SetLovingWallpaper("matrix");
                }
                else app.SetWallpaper("matrix");
                PopulateWallpaperList();
                RefreshUi();
            });
            btnWpFolder = MakeButton("Folder", 606, 31, 74, 27, (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.WallpapersDir);
                    Process.Start("explorer.exe", "\"" + AppPaths.WallpapersDir + "\"");
                }
                catch { }
            });
            cardWp.Controls.AddRange(new Control[] { btnAddWp, btnDefaultWp, btnWpFolder });

            lblWpOp = AddLabel(cardWp, "Opacity", 9f, FontStyle.Regular, DimText, 12, 70, 86, 22);
            sldWpOpacity = new CyanSlider { Minimum = 20, Maximum = 100, Value = 75, Height = 24 };
            lblWpOpacityVal = AddLabel(cardWp, "75%", 9.5f, FontStyle.Bold, Cyan, 294, 70, 44, 22);
            lblWpOpacityVal.TextAlign = ContentAlignment.MiddleRight;
            sldWpOpacity.ValueChanged += (s, e) => { lblWpOpacityVal.Text = sldWpOpacity.Value + "%"; };
            sldWpOpacity.ValueCommitted += (s, e) => { if (!suppressEvents) app.SetWallpaperOpacity(sldWpOpacity.Value); };
            lblWpHint = AddLabel(cardWp, "Supports GIF, MP4/MOV/WMV, PNG/JPG (100% = Wallpaper Showcase)", 8.5f, FontStyle.Regular, DimText, 348, 72, 340, 20);
            cardWp.Controls.AddRange(new Control[] { sldWpOpacity, lblWpHint });

            // Split Mode independent wallpaper rows
            lblSplitTrofeoWp = AddLabel(cardWp, "Thermalright", 9f, FontStyle.Regular, DimText, 12, 34, 86, 22);
            cmbSplitTrofeoWp = MakeCombo(new object[0]);
            cmbSplitTrofeoWp.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents && cmbSplitTrofeoWp.SelectedIndex >= 0 && cmbSplitTrofeoWp.SelectedIndex < wallpaperValues.Count)
                    app.SetTrofeoWallpaper(wallpaperValues[cmbSplitTrofeoWp.SelectedIndex]);
            };
            sldSplitTrofeoOp = new CyanSlider { Minimum = 20, Maximum = 100, Value = 75, Height = 24 };
            lblSplitTrofeoOpVal = AddLabel(cardWp, "75%", 9f, FontStyle.Bold, Cyan, 500, 34, 42, 22);
            lblSplitTrofeoOpVal.TextAlign = ContentAlignment.MiddleRight;
            sldSplitTrofeoOp.ValueChanged += (s, e) => { lblSplitTrofeoOpVal.Text = sldSplitTrofeoOp.Value + "%"; };
            sldSplitTrofeoOp.ValueCommitted += (s, e) => { if (!suppressEvents) app.SetTrofeoOpacity(sldSplitTrofeoOp.Value); };

            lblSplitLovingWp = AddLabel(cardWp, "Lovingcool", 9f, FontStyle.Regular, DimText, 12, 68, 86, 22);
            cmbSplitLovingWp = MakeCombo(new object[0]);
            cmbSplitLovingWp.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents && cmbSplitLovingWp.SelectedIndex >= 0 && cmbSplitLovingWp.SelectedIndex < wallpaperValues.Count)
                    app.SetLovingWallpaper(wallpaperValues[cmbSplitLovingWp.SelectedIndex]);
            };
            sldSplitLovingOp = new CyanSlider { Minimum = 20, Maximum = 100, Value = 75, Height = 24 };
            lblSplitLovingOpVal = AddLabel(cardWp, "75%", 9f, FontStyle.Bold, Cyan, 500, 68, 42, 22);
            lblSplitLovingOpVal.TextAlign = ContentAlignment.MiddleRight;
            sldSplitLovingOp.ValueChanged += (s, e) => { lblSplitLovingOpVal.Text = sldSplitLovingOp.Value + "%"; };
            sldSplitLovingOp.ValueCommitted += (s, e) => { if (!suppressEvents) app.SetLovingOpacity(sldSplitLovingOp.Value); };

            lblMusicWp = AddLabel(cardWp, "Music Bg", 9f, FontStyle.Regular, DimText, 12, 102, 86, 22);
            cmbMusicWp = MakeCombo(new object[0]);
            cmbMusicWp.SelectedIndexChanged += (s, e) =>
            {
                if (!suppressEvents && cmbMusicWp.SelectedIndex >= 0 && cmbMusicWp.SelectedIndex < musicWallpaperValues.Count)
                    app.SetMusicWallpaper(musicWallpaperValues[cmbMusicWp.SelectedIndex]);
            };

            cardWp.Controls.AddRange(new Control[] { cmbSplitTrofeoWp, sldSplitTrofeoOp, cmbSplitLovingWp, sldSplitLovingOp, cmbMusicWp });

            PopulateWallpaperList();

            Resize += (s, e) => LayoutAll();
            Load += (s, e) => LayoutAll();

            refreshTimer = new System.Windows.Forms.Timer { Interval = 500 };
            refreshTimer.Tick += (s, e) => { if (Visible) RefreshUi(); };
            VisibleChanged += (s, e) =>
            {
                if (Visible) { PopulateWallpaperList(); LayoutAll(); refreshTimer.Start(); RefreshUi(); }
                else refreshTimer.Stop();
            };
            FormClosing += (s, e) =>
            {
                if (!allowRealClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
        }

        void LayoutAll()
        {
            if (IsDisposed || ClientSize.Width < 100) return;
            SuspendLayout();
            bodyPanel.SuspendLayout();
            try
            {
                const int pad = 18;
                const int gap = 12;
                int hdrW = headerPanel.ClientSize.Width;
                int badgeW = Math.Min(190, Math.Max(110, hdrW / 4));
                lblHeaderBadge.Bounds = new Rectangle(Math.Max(pad, hdrW - pad - badgeW), 17, badgeW, 28);
                int titleMaxW = Math.Max(160, lblHeaderBadge.Left - pad - 10);
                lblTitle.Bounds = new Rectangle(pad, 11, titleMaxW, 26);
                lblSubtitle.Bounds = new Rectangle(pad + 1, 39, titleMaxW, 18);

                int scrollReserve = bodyPanel.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
                int cw = Math.Max(380, bodyPanel.ClientSize.Width - pad * 2 - (scrollReserve > 0 ? 4 : 0));
                int y = 6;

                // 1. Display status cards (2 columns if wide enough, else stacked)
                if (cw >= 580)
                {
                    int halfW = (cw - gap) / 2;
                    cardTrofeo.Bounds = new Rectangle(pad, y, halfW, 112);
                    cardLoving.Bounds = new Rectangle(pad + halfW + gap, y, cw - halfW - gap, 112);
                    y += 112 + gap;
                }
                else
                {
                    cardTrofeo.Bounds = new Rectangle(pad, y, cw, 110);
                    y += 110 + gap;
                    cardLoving.Bounds = new Rectangle(pad, y, cw, 110);
                    y += 110 + gap;
                }
                lblTrofeoInfo.Bounds = new Rectangle(12, 30, cardTrofeo.Width - 24, cardTrofeo.Height - 36);
                lblLovingInfo.Bounds = new Rectangle(12, 30, cardLoving.Width - 24, cardLoving.Height - 36);

                // 2. Telemetry card
                int telH = cw >= 620 ? 104 : 122;
                cardTel.Bounds = new Rectangle(pad, y, cw, telH);
                lblTelemetry.Bounds = new Rectangle(12, 30, cw - 24, telH - 36);
                y += telH + gap;

                // 3. Display Layout & Screen Mode card (Duplicate vs Split)
                bool isSplit = app.cfg.IsSplitMode;
                lastLayoutWasSplit = isSplit;
                int innerW = cw - 24;
                int tabW = (innerW - 8) / 2;
                btnLayoutDup.Bounds = new Rectangle(12, 30, tabW, 28);
                btnLayoutSplit.Bounds = new Rectangle(12 + tabW + 8, 30, innerW - tabW - 8, 28);

                for (int i = 0; i < 5; i++) modeButtons[i].Visible = !isSplit;
                lblSplitTrofeoMode.Visible = isSplit;
                cmbSplitTrofeoMode.Visible = isSplit;
                lblSplitLovingMode.Visible = isSplit;
                cmbSplitLovingMode.Visible = isSplit;

                if (!isSplit)
                {
                    cardMode.Bounds = new Rectangle(pad, y, cw, 110);
                    int btnGap = 8;
                    int btnTotalW = innerW - btnGap * 4;
                    int btnW = Math.Max(64, btnTotalW / 5);
                    for (int i = 0; i < 5; i++)
                    {
                        int bx = 12 + i * (btnW + btnGap);
                        int bw = (i == 4) ? Math.Max(btnW, cw - 12 - bx) : btnW;
                        modeButtons[i].Bounds = new Rectangle(bx, 68, bw, 32);
                    }
                    y += 110 + gap;
                }
                else
                {
                    if (cw >= 640)
                    {
                        int colGap = 20;
                        int colW = (innerW - colGap) / 2;
                        int lW = 126;
                        lblSplitTrofeoMode.Bounds = new Rectangle(12, 70, lW, 22);
                        cmbSplitTrofeoMode.Bounds = new Rectangle(12 + lW, 68, Math.Max(120, colW - lW), 25);
                        lblSplitLovingMode.Bounds = new Rectangle(12 + colW + colGap, 70, lW, 22);
                        cmbSplitLovingMode.Bounds = new Rectangle(12 + colW + colGap + lW, 68, Math.Max(120, colW - lW), 25);
                        cardMode.Bounds = new Rectangle(pad, y, cw, 108);
                        y += 108 + gap;
                    }
                    else
                    {
                        int lW = 126;
                        lblSplitTrofeoMode.Bounds = new Rectangle(12, 70, lW, 22);
                        cmbSplitTrofeoMode.Bounds = new Rectangle(12 + lW, 68, Math.Max(120, innerW - lW), 25);
                        lblSplitLovingMode.Bounds = new Rectangle(12, 104, lW, 22);
                        cmbSplitLovingMode.Bounds = new Rectangle(12 + lW, 102, Math.Max(120, innerW - lW), 25);
                        cardMode.Bounds = new Rectangle(pad, y, cw, 140);
                        y += 140 + gap;
                    }
                }

                // 4. Display & Engine Settings card (2 columns if >= 640px, else single column)
                bool twoCol = cw >= 640;
                if (twoCol)
                {
                    int colGap = 24;
                    int colW = (innerW - colGap) / 2;
                    int c1x = 12;
                    int c2x = 12 + colW + colGap;
                    int lblW = 122;
                    int ctrlW1 = Math.Max(110, colW - lblW);
                    int ctrlW2 = Math.Max(110, colW - lblW);

                    // Row 1: Rotations
                    lblTrofeoRot.Bounds = new Rectangle(c1x, 35, lblW, 22);
                    cmbTrofeoRotate.Bounds = new Rectangle(c1x + lblW, 33, ctrlW1, 25);
                    lblLovingRot.Bounds = new Rectangle(c2x, 35, lblW, 22);
                    cmbRotate.Bounds = new Rectangle(c2x + lblW, 33, ctrlW2, 25);

                    // Row 2: Brightness slider + Synced FPS
                    lblBright.Bounds = new Rectangle(c1x, 73, lblW, 22);
                    int valW = 44;
                    sldBrightness.Bounds = new Rectangle(c1x + lblW, 71, Math.Max(70, ctrlW1 - valW - 6), 24);
                    lblBrightnessVal.Bounds = new Rectangle(sldBrightness.Right + 4, 72, valW, 22);

                    lblFps.Bounds = new Rectangle(c2x, 73, 76, 22);
                    int fx = c2x + 78;
                    int applyW = 54;
                    int numW = Math.Max(44, Math.Min(56, (c2x + colW - fx - applyW - 76) / 2));
                    lblIdle.Bounds = new Rectangle(fx, 74, 26, 20);
                    numIdleFps.Bounds = new Rectangle(fx + 28, 71, numW, 24);
                    lblActive.Bounds = new Rectangle(numIdleFps.Right + 6, 74, 40, 20);
                    numActiveFps.Bounds = new Rectangle(lblActive.Right + 2, 71, numW, 24);
                    btnApplyFps.Bounds = new Rectangle(Math.Min(c2x + colW - applyW, numActiveFps.Right + 6), 70, applyW, 25);

                    // Row 3: Weather City
                    lblWeather.Bounds = new Rectangle(c1x, 111, lblW, 22);
                    btnSetCity.Bounds = new Rectangle(c1x + colW - 58, 108, 58, 25);
                    txtWeatherCity.Bounds = new Rectangle(c1x + lblW, 109, Math.Max(80, btnSetCity.Left - (c1x + lblW) - 6), 24);

                    // Row 4: Sleep Sync checkbox
                    chkSleepSync.Bounds = new Rectangle(c1x, 146, innerW, 24);
                    cardCfg.Bounds = new Rectangle(pad, y, cw, 180);
                    y += 180 + gap;
                }
                else
                {
                    int lblW = 126;
                    int ctrlW = Math.Max(140, innerW - lblW);
                    int ry = 34;
                    lblTrofeoRot.Bounds = new Rectangle(12, ry + 2, lblW, 22);
                    cmbTrofeoRotate.Bounds = new Rectangle(12 + lblW, ry, ctrlW, 25);
                    ry += 34;
                    lblLovingRot.Bounds = new Rectangle(12, ry + 2, lblW, 22);
                    cmbRotate.Bounds = new Rectangle(12 + lblW, ry, ctrlW, 25);
                    ry += 34;
                    lblBright.Bounds = new Rectangle(12, ry + 2, lblW, 22);
                    sldBrightness.Bounds = new Rectangle(12 + lblW, ry, Math.Max(80, ctrlW - 50), 24);
                    lblBrightnessVal.Bounds = new Rectangle(sldBrightness.Right + 4, ry + 1, 44, 22);
                    ry += 34;
                    lblFps.Bounds = new Rectangle(12, ry + 2, 76, 22);
                    lblIdle.Bounds = new Rectangle(94, ry + 3, 26, 20);
                    numIdleFps.Bounds = new Rectangle(122, ry, 52, 24);
                    lblActive.Bounds = new Rectangle(182, ry + 3, 40, 20);
                    numActiveFps.Bounds = new Rectangle(224, ry, 52, 24);
                    btnApplyFps.Bounds = new Rectangle(284, ry - 1, 58, 25);
                    ry += 34;
                    lblWeather.Bounds = new Rectangle(12, ry + 2, lblW, 22);
                    btnSetCity.Bounds = new Rectangle(12 + innerW - 58, ry - 1, 58, 25);
                    txtWeatherCity.Bounds = new Rectangle(12 + lblW, ry, Math.Max(80, btnSetCity.Left - (12 + lblW) - 6), 24);
                    ry += 34;
                    chkSleepSync.Bounds = new Rectangle(12, ry, innerW, 24);
                    ry += 32;
                    cardCfg.Bounds = new Rectangle(pad, y, cw, ry);
                    y += ry + gap;
                }

                // 5. Live Wallpaper card (shared in Duplicate mode, independent per-screen in Split mode)
                lblWpBg.Visible = !isSplit;
                cmbWallpaper.Visible = !isSplit;
                lblWpOp.Visible = !isSplit;
                sldWpOpacity.Visible = !isSplit;
                lblWpOpacityVal.Visible = !isSplit;
                lblSplitTrofeoWp.Visible = isSplit;
                cmbSplitTrofeoWp.Visible = isSplit;
                sldSplitTrofeoOp.Visible = isSplit;
                lblSplitTrofeoOpVal.Visible = isSplit;
                lblSplitLovingWp.Visible = isSplit;
                cmbSplitLovingWp.Visible = isSplit;
                sldSplitLovingOp.Visible = isSplit;
                lblSplitLovingOpVal.Visible = isSplit;

                int wpH;
                if (!isSplit)
                {
                    if (cw >= 600)
                    {
                        lblWpBg.Bounds = new Rectangle(12, 35, 84, 22);
                        btnWpFolder.Bounds = new Rectangle(cw - 12 - 70, 32, 70, 27);
                        btnDefaultWp.Bounds = new Rectangle(btnWpFolder.Left - 6 - 104, 32, 104, 27);
                        btnAddWp.Bounds = new Rectangle(btnDefaultWp.Left - 6 - 102, 32, 102, 27);
                        cmbWallpaper.Bounds = new Rectangle(98, 33, Math.Max(120, btnAddWp.Left - 98 - 8), 25);

                        lblWpOp.Bounds = new Rectangle(12, 73, 84, 22);
                        int sliderW = Math.Max(120, Math.Min(230, cw / 3));
                        sldWpOpacity.Bounds = new Rectangle(98, 71, sliderW, 24);
                        lblWpOpacityVal.Bounds = new Rectangle(sldWpOpacity.Right + 4, 72, 44, 22);
                        lblWpHint.Bounds = new Rectangle(lblWpOpacityVal.Right + 10, 74, Math.Max(80, cw - 12 - (lblWpOpacityVal.Right + 10)), 20);

                        lblMusicWp.Bounds = new Rectangle(12, 107, 84, 22);
                        cmbMusicWp.Bounds = new Rectangle(98, 105, Math.Max(160, cw - 110), 25);
                        wpH = 142;
                    }
                    else
                    {
                        lblWpBg.Bounds = new Rectangle(12, 35, 84, 22);
                        cmbWallpaper.Bounds = new Rectangle(98, 33, Math.Max(120, cw - 110), 25);
                        int bw3 = (innerW - 12) / 3;
                        btnAddWp.Bounds = new Rectangle(12, 66, bw3, 27);
                        btnDefaultWp.Bounds = new Rectangle(12 + bw3 + 6, 66, bw3, 27);
                        btnWpFolder.Bounds = new Rectangle(12 + (bw3 + 6) * 2, 66, innerW - (bw3 + 6) * 2, 27);

                        lblWpOp.Bounds = new Rectangle(12, 105, 84, 22);
                        sldWpOpacity.Bounds = new Rectangle(98, 103, Math.Max(100, cw - 156), 24);
                        lblWpOpacityVal.Bounds = new Rectangle(sldWpOpacity.Right + 4, 104, 44, 22);
                        lblMusicWp.Bounds = new Rectangle(12, 137, 84, 22);
                        cmbMusicWp.Bounds = new Rectangle(98, 135, Math.Max(120, cw - 110), 25);
                        lblWpHint.Bounds = new Rectangle(12, 168, innerW, 18);
                        wpH = 194;
                    }
                }
                else
                {
                    int lW = 86;
                    int valW = 42;
                    if (cw >= 600)
                    {
                        int sldW = Math.Max(110, Math.Min(185, cw / 4));
                        int cmbW = Math.Max(140, cw - 12 - valW - 6 - sldW - 10 - (12 + lW));

                        lblSplitTrofeoWp.Bounds = new Rectangle(12, 35, lW, 22);
                        cmbSplitTrofeoWp.Bounds = new Rectangle(12 + lW, 33, cmbW, 25);
                        sldSplitTrofeoOp.Bounds = new Rectangle(cmbSplitTrofeoWp.Right + 10, 33, sldW, 24);
                        lblSplitTrofeoOpVal.Bounds = new Rectangle(sldSplitTrofeoOp.Right + 4, 34, valW, 22);

                        lblSplitLovingWp.Bounds = new Rectangle(12, 71, lW, 22);
                        cmbSplitLovingWp.Bounds = new Rectangle(12 + lW, 69, cmbW, 25);
                        sldSplitLovingOp.Bounds = new Rectangle(cmbSplitLovingWp.Right + 10, 69, sldW, 24);
                        lblSplitLovingOpVal.Bounds = new Rectangle(sldSplitLovingOp.Right + 4, 70, valW, 22);

                        lblMusicWp.Bounds = new Rectangle(12, 107, lW, 22);
                        cmbMusicWp.Bounds = new Rectangle(12 + lW, 105, Math.Max(160, cw - 12 - (12 + lW)), 25);

                        btnAddWp.Bounds = new Rectangle(12, 140, 108, 27);
                        btnDefaultWp.Bounds = new Rectangle(btnAddWp.Right + 6, 140, 108, 27);
                        btnWpFolder.Bounds = new Rectangle(btnDefaultWp.Right + 6, 140, 74, 27);
                        lblWpHint.Bounds = new Rectangle(btnWpFolder.Right + 10, 144, Math.Max(60, cw - 12 - (btnWpFolder.Right + 10)), 20);
                        wpH = 178;
                    }
                    else
                    {
                        lblSplitTrofeoWp.Bounds = new Rectangle(12, 35, lW, 22);
                        cmbSplitTrofeoWp.Bounds = new Rectangle(12 + lW, 33, Math.Max(120, innerW - lW), 25);
                        sldSplitTrofeoOp.Bounds = new Rectangle(12 + lW, 64, Math.Max(100, innerW - lW - valW - 6), 24);
                        lblSplitTrofeoOpVal.Bounds = new Rectangle(sldSplitTrofeoOp.Right + 4, 65, valW, 22);

                        lblSplitLovingWp.Bounds = new Rectangle(12, 98, lW, 22);
                        cmbSplitLovingWp.Bounds = new Rectangle(12 + lW, 96, Math.Max(120, innerW - lW), 25);
                        sldSplitLovingOp.Bounds = new Rectangle(12 + lW, 127, Math.Max(100, innerW - lW - valW - 6), 24);
                        lblSplitLovingOpVal.Bounds = new Rectangle(sldSplitLovingOp.Right + 4, 128, valW, 22);

                        lblMusicWp.Bounds = new Rectangle(12, 160, lW, 22);
                        cmbMusicWp.Bounds = new Rectangle(12 + lW, 158, Math.Max(120, innerW - lW), 25);

                        int bw3 = (innerW - 12) / 3;
                        btnAddWp.Bounds = new Rectangle(12, 192, bw3, 27);
                        btnDefaultWp.Bounds = new Rectangle(12 + bw3 + 6, 192, bw3, 27);
                        btnWpFolder.Bounds = new Rectangle(12 + (bw3 + 6) * 2, 192, innerW - (bw3 + 6) * 2, 27);
                        lblWpHint.Bounds = new Rectangle(12, 224, innerW, 18);
                        wpH = 248;
                    }
                }
                cardWp.Bounds = new Rectangle(pad, y, cw, wpH);
                y += wpH + 14;

                // Update card heading widths & repaint borders cleanly
                foreach (var card in new[] { cardTrofeo, cardLoving, cardTel, cardMode, cardCfg, cardWp })
                {
                    if (card.Controls.Count > 0) card.Controls[0].Width = Math.Max(60, card.Width - 24);
                    card.Invalidate();
                }

                // Footer buttons
                int fw = footerPanel.ClientSize.Width;
                if (fw >= 580)
                {
                    btnReconnect.Bounds = new Rectangle(pad, 10, 146, 32);
                    btnOpenDir.Bounds = new Rectangle(btnReconnect.Right + 8, 10, 152, 32);
                    btnExit.Bounds = new Rectangle(fw - pad - 96, 10, 96, 32);
                    btnHide.Bounds = new Rectangle(btnExit.Left - 8 - 108, 10, 108, 32);
                }
                else
                {
                    int bGap = 6;
                    int bw = Math.Max(80, (fw - pad * 2 - bGap * 3) / 4);
                    btnReconnect.Bounds = new Rectangle(pad, 10, bw, 32);
                    btnOpenDir.Bounds = new Rectangle(btnReconnect.Right + bGap, 10, bw, 32);
                    btnHide.Bounds = new Rectangle(btnOpenDir.Right + bGap, 10, bw, 32);
                    btnExit.Bounds = new Rectangle(btnHide.Right + bGap, 10, Math.Max(bw, fw - pad - (btnHide.Right + bGap)), 32);
                }
                footerPanel.Invalidate();
            }
            finally
            {
                bodyPanel.ResumeLayout(true);
                ResumeLayout(true);
            }
        }

        public void ForceClose()
        {
            allowRealClose = true;
            try { refreshTimer.Stop(); Close(); } catch { }
        }

        public void RefreshUi()
        {
            TelemetrySnapshot snap = app.GetSnapshot();
            bool effOff = app.IsEffectiveOff;
            lblHeaderBadge.Text = snap.MasterStatus.ToUpperInvariant();
            lblHeaderBadge.BackColor = effOff ? Color.FromArgb(120, 48, 60) : Cyan;
            lblHeaderBadge.ForeColor = effOff ? Ice : BgDark;

            lblTrofeoInfo.Text = string.Format(
                "Status: {0}\nRotation: {1}\u00b0   |   Brightness: {2}%\nFPS Target: {3} idle / {4} active\nWeather: {5}",
                snap.TrofeoStatus, app.cfg.TrofeoRotate, app.cfg.Brightness,
                app.cfg.IdleFps, app.cfg.ActiveFps, snap.WeatherSummary);

            lblLovingInfo.Text = string.Format(
                "Status: {0}\nRotation: {1}   |   Brightness: {2}%\nFPS Target: {3} idle / {4} active\nPawnIO Driver: {5}",
                snap.LovingcoolStatus,
                app.cfg.Rotate < 0 ? "Auto" : (app.cfg.Rotate + "\u00b0"),
                app.cfg.Brightness, app.cfg.IdleFps, app.cfg.ActiveFps,
                string.IsNullOrEmpty(snap.PawnStatus) ? "N/A" : snap.PawnStatus);

            string gpuExtra = snap.GpuHotspot > 0
                ? string.Format("HS {0:0}\u00b0C", snap.GpuHotspot)
                : string.Format("{0:0} MHz", snap.GpuClockMHz);

            lblTelemetry.Text = string.Format(
                "CPU ({0}): {1:0}%  ·  {2:0.0}\u00b0C  ·  {3:0.0}W  ·  {4:0.00} GHz\n" +
                "GPU ({5}): {6:0}% (Game {7:0}%)  ·  {8:0}\u00b0C  ·  {9}  ·  {10:0}W\n" +
                "RAM: {11:0.0}/{12:0.0} GB ({13:0}%)  ·  NET: {14:0}/{15:0} KB/s  ·  Game: {16}  ·  Media: {17}",
                snap.CpuShortName, snap.CpuLoad, snap.CpuTemp, snap.CpuPower, snap.CpuGhz,
                snap.GpuShortName, snap.GpuLoad, snap.EffectiveGpuLoad, snap.GpuTemp, gpuExtra, snap.GpuPower,
                snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, snap.NetDownKbps, snap.NetUpKbps,
                snap.IsGameActive ? snap.GameTitle : "None", snap.MediaSummary);

            bool isSplit = app.cfg.IsSplitMode;
            if (isSplit != lastLayoutWasSplit) LayoutAll();

            btnLayoutDup.BackColor = !isSplit ? Cyan : Color.FromArgb(11, 34, 48);
            btnLayoutDup.ForeColor = !isSplit ? BgDark : Ice;
            btnLayoutSplit.BackColor = isSplit ? Cyan : Color.FromArgb(11, 34, 48);
            btnLayoutSplit.ForeColor = isSplit ? BgDark : Ice;

            string activeKey = app.IsManualScreenOff ? "off" : app.cfg.Mode;
            for (int i = 0; i < modeButtons.Length; i++)
            {
                bool on = string.Equals(modeKeys[i], activeKey, StringComparison.OrdinalIgnoreCase);
                modeButtons[i].BackColor = on ? Cyan : Color.FromArgb(11, 34, 48);
                modeButtons[i].ForeColor = on ? BgDark : Ice;
            }

            suppressEvents = true;
            try
            {
                if (!cmbSplitTrofeoMode.Focused)
                {
                    int ti = Array.IndexOf(trofeoSplitKeys, (app.cfg.TrofeoMode ?? "auto").ToLowerInvariant());
                    if (ti < 0) ti = 0;
                    if (cmbSplitTrofeoMode.SelectedIndex != ti) cmbSplitTrofeoMode.SelectedIndex = ti;
                }
                if (!cmbSplitLovingMode.Focused)
                {
                    int li = Array.IndexOf(lovingSplitKeys, (app.cfg.LovingMode ?? "auto").ToLowerInvariant());
                    if (li < 0) li = 0;
                    if (cmbSplitLovingMode.SelectedIndex != li) cmbSplitLovingMode.SelectedIndex = li;
                }
                if (!cmbTrofeoRotate.Focused)
                    cmbTrofeoRotate.SelectedIndex = app.cfg.TrofeoRotate == 0 ? 1 : 0;
                if (!cmbRotate.Focused)
                {
                    int[] rots = { -1, 0, 90, 180, 270 };
                    int rIdx = Array.IndexOf(rots, app.cfg.Rotate);
                    if (rIdx >= 0 && cmbRotate.SelectedIndex != rIdx) cmbRotate.SelectedIndex = rIdx;
                }
                if (!sldBrightness.IsDragging && sldBrightness.Value != app.cfg.Brightness)
                {
                    sldBrightness.Value = Math.Max(10, Math.Min(100, app.cfg.Brightness));
                    lblBrightnessVal.Text = sldBrightness.Value + "%";
                }
                if (!numIdleFps.Focused) numIdleFps.Value = Math.Max(1, Math.Min(30, app.cfg.IdleFps));
                if (!numActiveFps.Focused) numActiveFps.Value = Math.Max(5, Math.Min(60, app.cfg.ActiveFps));
                if (!txtWeatherCity.Focused && txtWeatherCity.Text != app.cfg.WeatherCity) txtWeatherCity.Text = app.cfg.WeatherCity;
                chkSleepSync.Checked = app.cfg.SyncMonitorSleep;
                SyncWallpaperCombo(cmbWallpaper, app.cfg.Wallpaper);
                SyncWallpaperCombo(cmbSplitTrofeoWp, app.cfg.TrofeoWallpaper);
                SyncWallpaperCombo(cmbSplitLovingWp, app.cfg.LovingWallpaper);
                if (!cmbMusicWp.Focused)
                {
                    int mi = musicWallpaperValues.FindIndex(v => string.Equals(v, app.cfg.MusicWallpaper ?? "same", StringComparison.OrdinalIgnoreCase));
                    if (mi < 0) mi = 0;
                    if (cmbMusicWp.SelectedIndex != mi) cmbMusicWp.SelectedIndex = mi;
                }
                if (!sldWpOpacity.IsDragging && sldWpOpacity.Value != app.cfg.WallpaperOpacity)
                {
                    sldWpOpacity.Value = Math.Max(20, Math.Min(100, app.cfg.WallpaperOpacity));
                    lblWpOpacityVal.Text = sldWpOpacity.Value + "%";
                }
                if (!sldSplitTrofeoOp.IsDragging && sldSplitTrofeoOp.Value != app.cfg.TrofeoOpacity)
                {
                    sldSplitTrofeoOp.Value = Math.Max(20, Math.Min(100, app.cfg.TrofeoOpacity));
                    lblSplitTrofeoOpVal.Text = sldSplitTrofeoOp.Value + "%";
                }
                if (!sldSplitLovingOp.IsDragging && sldSplitLovingOp.Value != app.cfg.LovingOpacity)
                {
                    sldSplitLovingOp.Value = Math.Max(20, Math.Min(100, app.cfg.LovingOpacity));
                    lblSplitLovingOpVal.Text = sldSplitLovingOp.Value + "%";
                }
            }
            finally { suppressEvents = false; }
        }

        void SyncWallpaperCombo(ComboBox cmb, string spec)
        {
            if (cmb.Focused) return;
            int idx = wallpaperValues.FindIndex(v => string.Equals(v, spec, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && !string.IsNullOrWhiteSpace(spec))
            {
                PopulateWallpaperList();
                idx = wallpaperValues.FindIndex(v => string.Equals(v, spec, StringComparison.OrdinalIgnoreCase));
            }
            if (idx >= 0 && cmb.SelectedIndex != idx) cmb.SelectedIndex = idx;
        }

        void PopulateWallpaperList()
        {
            bool prevSup = suppressEvents;
            suppressEvents = true;
            try
            {
                wallpaperValues.Clear();
                musicWallpaperValues.Clear();
                cmbWallpaper.Items.Clear();
                cmbSplitTrofeoWp.Items.Clear();
                cmbSplitLovingWp.Items.Clear();
                cmbMusicWp.Items.Clear();

                musicWallpaperValues.Add("same");
                cmbMusicWp.Items.Add("Same as Normal Wallpaper");

                AddWpItem("matrix", "Matrix Rain (Default)");
                AddWpItem("cybergrid", "Cyber Grid (Live)");
                AddWpItem("starfield", "Starfield Warp (Live)");
                AddWpItem("aurora", "Aurora Waves (Live)");
                AddWpItem("none", "Solid Dark (None)");

                try
                {
                    Directory.CreateDirectory(AppPaths.WallpapersDir);
                    string[] exts = { ".gif", ".mp4", ".mov", ".wmv", ".avi", ".mkv", ".png", ".jpg", ".jpeg", ".bmp" };
                    var files = Directory.GetFiles(AppPaths.WallpapersDir);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in files)
                    {
                        string ext = Path.GetExtension(f) ?? "";
                        if (Array.Exists(exts, x => x.Equals(ext, StringComparison.OrdinalIgnoreCase)))
                        {
                            string fname = Path.GetFileName(f);
                            AddWpItem(fname, "Custom: " + fname);
                        }
                    }
                }
                catch { }

                foreach (string cur in new[] { app.cfg.Wallpaper, app.cfg.TrofeoWallpaper, app.cfg.LovingWallpaper })
                {
                    if (!string.IsNullOrWhiteSpace(cur) && wallpaperValues.FindIndex(v => string.Equals(v, cur, StringComparison.OrdinalIgnoreCase)) < 0)
                        AddWpItem(cur, "Custom: " + Path.GetFileName(cur));
                }
                SyncWallpaperCombo(cmbWallpaper, app.cfg.Wallpaper ?? "matrix");
                SyncWallpaperCombo(cmbSplitTrofeoWp, app.cfg.TrofeoWallpaper ?? "matrix");
                SyncWallpaperCombo(cmbSplitLovingWp, app.cfg.LovingWallpaper ?? "matrix");
                int mi = musicWallpaperValues.FindIndex(v => string.Equals(v, app.cfg.MusicWallpaper ?? "same", StringComparison.OrdinalIgnoreCase));
                if (mi >= 0) cmbMusicWp.SelectedIndex = mi;
                else if (cmbMusicWp.Items.Count > 0) cmbMusicWp.SelectedIndex = 0;
            }
            finally { suppressEvents = prevSup; }
        }

        void AddWpItem(string value, string label)
        {
            wallpaperValues.Add(value);
            musicWallpaperValues.Add(value);
            cmbWallpaper.Items.Add(label);
            cmbSplitTrofeoWp.Items.Add(label);
            cmbSplitLovingWp.Items.Add(label);
            cmbMusicWp.Items.Add(label);
        }

        void BrowseAndAddWallpaper()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Select Custom Live Wallpaper (GIF, MP4/Video, or Image)";
                dlg.Filter = "Live Wallpapers & Images|*.gif;*.mp4;*.mov;*.wmv;*.avi;*.mkv;*.png;*.jpg;*.jpeg;*.bmp|Animated GIF (*.gif)|*.gif|Video (*.mp4;*.mov;*.wmv;*.avi;*.mkv)|*.mp4;*.mov;*.wmv;*.avi;*.mkv|Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.FileName)) return;

                try
                {
                    Directory.CreateDirectory(AppPaths.WallpapersDir);
                    string src = dlg.FileName;
                    string fname = Path.GetFileName(src);
                    string dst = Path.Combine(AppPaths.WallpapersDir, fname);
                    if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                        File.Copy(src, dst, true);
                    app.SetWallpaper(fname);
                    PopulateWallpaperList();
                    RefreshUi();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not add wallpaper:\n" + ex.Message, "NullHUD", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        static ComboBox MakeCombo(object[] items)
        {
            var c = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = BgDark,
                ForeColor = Ice,
                FlatStyle = FlatStyle.Flat
            };
            if (items != null && items.Length > 0) c.Items.AddRange(items);
            return c;
        }

        Panel AddCard(Control parent, string heading)
        {
            var p = new Panel { BackColor = CardBg };
            p.Paint += (s, e) =>
            {
                using (var pen = new Pen(CardBorder, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            };
            AddLabel(p, heading, 8.5f, FontStyle.Bold, Cyan, 12, 8, 300, 18);
            parent.Controls.Add(p);
            return p;
        }

        static Label AddLabel(Control parent, string text, float size, FontStyle style, Color color, int x, int y, int w, int h)
        {
            var l = new Label
            {
                Text = text,
                Font = new Font("Segoe UI", size, style),
                ForeColor = color,
                Location = new Point(x, y),
                Size = new Size(w, h)
            };
            parent.Controls.Add(l);
            return l;
        }

        static Button MakeButton(string text, int x, int y, int w, int h, EventHandler onClick)
        {
            var b = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, h),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(11, 34, 48),
                ForeColor = Ice,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = CardBorder;
            b.FlatAppearance.BorderSize = 1;
            b.Click += onClick;
            return b;
        }

        static NumericUpDown MakeNumeric(int x, int y, int w, int min, int max)
        {
            return new NumericUpDown
            {
                Location = new Point(x, y),
                Size = new Size(w, 24),
                Minimum = min,
                Maximum = max,
                BackColor = BgDark,
                ForeColor = Ice,
                BorderStyle = BorderStyle.FixedSingle
            };
        }
    }


    static class SapphireGpuRgbController
    {
        const int Addr7 = 0x28;
        const int I2cLine = 1;
        const int ActionWrite = 2;
        const int ActionReadRepStart = 3;

        const int RegExtCtrl = 0x0F;
        const int RegMode = 0x10;
        const int RegRed = 0x1A;
        const int RegGreen = 0x1B;
        const int RegBlue = 0x1C;
        const int RegBrightness = 0x3E;

        const byte ModeCustomStatic = 0x06;
        const byte ModeOff = 0x07;

        public delegate IntPtr AdlAlloc(int size);
        static readonly AdlAlloc AllocDel = AllocMem;
        static IntPtr AllocMem(int size) { return Marshal.AllocHGlobal(size); }

        [StructLayout(LayoutKind.Sequential)]
        struct ADLI2C
        {
            public int iSize;
            public int iLine;
            public int iAddress;
            public int iOffset;
            public int iAction;
            public int iSpeed;
            public int iDataSize;
            public IntPtr pcData;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Create(AdlAlloc cb, int enumConnected, out IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Destroy(IntPtr ctx);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int num);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_Active_Get(IntPtr ctx, int adapterIndex, out int status);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Display_WriteAndReadI2C(IntPtr ctx, int adapterIndex, ref ADLI2C i2c);

        static readonly object RgbLock = new object();
        static bool lastAppliedOff;
        static bool hasSavedState;
        static byte savedMode = ModeCustomStatic;
        static byte savedExt = 0;
        static byte savedR = 0;
        static byte savedG = 31;
        static byte savedB = 255;
        static byte savedBri = 10;

        static bool ReadReg(IntPtr ctx, int adapter, int reg, out byte val)
        {
            val = 0;
            IntPtr buf = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteByte(buf, 0, 0);
                var i2c = new ADLI2C
                {
                    iSize = Marshal.SizeOf(typeof(ADLI2C)),
                    iLine = I2cLine,
                    iAddress = Addr7 << 1,
                    iOffset = reg,
                    iAction = ActionReadRepStart,
                    iSpeed = 100,
                    iDataSize = 1,
                    pcData = buf
                };
                if (ADL2_Display_WriteAndReadI2C(ctx, adapter, ref i2c) == 0)
                {
                    val = Marshal.ReadByte(buf, 0);
                    return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static bool WriteReg(IntPtr ctx, int adapter, int reg, byte val)
        {
            IntPtr buf = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteByte(buf, 0, val);
                var i2c = new ADLI2C
                {
                    iSize = Marshal.SizeOf(typeof(ADLI2C)),
                    iLine = I2cLine,
                    iAddress = Addr7 << 1,
                    iOffset = reg,
                    iAction = ActionWrite,
                    iSpeed = 100,
                    iDataSize = 1,
                    pcData = buf
                };
                return ADL2_Display_WriteAndReadI2C(ctx, adapter, ref i2c) == 0;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static int FindSapphireAdapter(IntPtr ctx)
        {
            int n;
            if (ADL2_Adapter_NumberOfAdapters_Get(ctx, out n) != 0) return -1;
            for (int a = 0; a < n; a++)
            {
                int act = 0;
                if (ADL2_Adapter_Active_Get(ctx, a, out act) != 0 || act == 0) continue;
                byte probe;
                if (ReadReg(ctx, a, RegMode, out probe)) return a;
            }
            return -1;
        }

        public static void SetOff(bool off, Action<string> logFn)
        {
            lock (RgbLock)
            {
                if (off == lastAppliedOff) return;
                IntPtr ctx = IntPtr.Zero;
                try
                {
                    if (ADL2_Main_Control_Create(AllocDel, 1, out ctx) != 0) return;
                    int adapter = FindSapphireAdapter(ctx);
                    if (adapter < 0) return;

                    if (off)
                    {
                        byte curMode, curExt, curR, curG, curB, curBri;
                        if (ReadReg(ctx, adapter, RegMode, out curMode))
                        {
                            ReadReg(ctx, adapter, RegExtCtrl, out curExt);
                            ReadReg(ctx, adapter, RegRed, out curR);
                            ReadReg(ctx, adapter, RegGreen, out curG);
                            ReadReg(ctx, adapter, RegBlue, out curB);
                            ReadReg(ctx, adapter, RegBrightness, out curBri);
                            if (curMode != ModeOff)
                            {
                                savedMode = curMode;
                                savedExt = curExt;
                                savedR = curR;
                                savedG = curG;
                                savedB = curB;
                                savedBri = curBri;
                                hasSavedState = true;
                            }
                            if (curExt != 0) WriteReg(ctx, adapter, RegExtCtrl, 0);
                            if (WriteReg(ctx, adapter, RegMode, ModeOff))
                            {
                                lastAppliedOff = true;
                                if (logFn != null)
                                    logFn(string.Format("Sapphire GPU RGB turned OFF (saved mode=0x{0:X2} rgb={1},{2},{3} bri={4})",
                                        savedMode, savedR, savedG, savedB, savedBri));
                            }
                        }
                    }
                    else
                    {
                        byte targetMode = (hasSavedState && savedMode != ModeOff) ? savedMode : ModeCustomStatic;
                        WriteReg(ctx, adapter, RegExtCtrl, savedExt);
                        WriteReg(ctx, adapter, RegRed, savedR);
                        WriteReg(ctx, adapter, RegGreen, savedG);
                        WriteReg(ctx, adapter, RegBlue, savedB);
                        WriteReg(ctx, adapter, RegBrightness, savedBri);
                        if (WriteReg(ctx, adapter, RegMode, targetMode))
                        {
                            lastAppliedOff = false;
                            if (logFn != null)
                                logFn(string.Format("Sapphire GPU RGB restored static (mode=0x{0:X2} rgb={1},{2},{3} bri={4})",
                                    targetMode, savedR, savedG, savedB, savedBri));
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (logFn != null) logFn("Sapphire GPU RGB error: " + ex.Message);
                }
                finally
                {
                    if (ctx != IntPtr.Zero) { try { ADL2_Main_Control_Destroy(ctx); } catch { } }
                }
            }
        }
    }


    sealed class DisplayPowerWatcher : NativeWindow, IDisposable
    {
        static readonly Guid GuidConsoleDisplayState = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        static readonly Guid GuidSessionDisplayStatus = new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
        static readonly Guid GuidMonitorPowerOn = new Guid("02731015-4510-4526-99e6-e5a17ebd1aea");
        const int WmPowerBroadcast = 0x0218;
        const int PbtApmSuspend = 0x0004;
        const int PbtApmResumeSuspend = 0x0007;
        const int PbtApmResumeAutomatic = 0x0012;
        const int PbtPowerSettingChange = 0x8013;

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, int Flags);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        readonly Action<bool> onStateChanged;
        IntPtr hConsole, hSession, hMonitor;
        bool? lastOff;

        public DisplayPowerWatcher(Action<bool> callback)
        {
            onStateChanged = callback;
            CreateHandle(new CreateParams());
            Guid g1 = GuidConsoleDisplayState, g2 = GuidSessionDisplayStatus, g3 = GuidMonitorPowerOn;
            hConsole = RegisterPowerSettingNotification(Handle, ref g1, 0);
            hSession = RegisterPowerSettingNotification(Handle, ref g2, 0);
            hMonitor = RegisterPowerSettingNotification(Handle, ref g3, 0);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmPowerBroadcast)
            {
                int wp = m.WParam.ToInt32();
                if (wp == PbtApmSuspend)
                {
                    ReportState(true);
                }
                else if (wp == PbtApmResumeAutomatic || wp == PbtApmResumeSuspend)
                {
                    ReportState(false);
                }
                else if (wp == PbtPowerSettingChange && m.LParam != IntPtr.Zero)
                {
                    byte[] gb = new byte[16];
                    Marshal.Copy(m.LParam, gb, 0, 16);
                    var g = new Guid(gb);
                    int len = Marshal.ReadInt32(m.LParam, 16);
                    if (len >= 4 && (g == GuidConsoleDisplayState || g == GuidSessionDisplayStatus || g == GuidMonitorPowerOn))
                    {
                        int val = Marshal.ReadInt32(m.LParam, 20);
                        ReportState(val == 0);
                    }
                }
            }
            base.WndProc(ref m);
        }

        void ReportState(bool off)
        {
            if (lastOff.HasValue && lastOff.Value == off) return;
            lastOff = off;
            if (onStateChanged != null) onStateChanged(off);
        }

        public void Dispose()
        {
            try
            {
                if (hConsole != IntPtr.Zero) { UnregisterPowerSettingNotification(hConsole); hConsole = IntPtr.Zero; }
                if (hSession != IntPtr.Zero) { UnregisterPowerSettingNotification(hSession); hSession = IntPtr.Zero; }
                if (hMonitor != IntPtr.Zero) { UnregisterPowerSettingNotification(hMonitor); hMonitor = IntPtr.Zero; }
                if (Handle != IntPtr.Zero) DestroyHandle();
            }
            catch { }
        }
    }


    // =========================================================================
    // LOVINGCOOL SERIAL DRIVER (USB-CDC VID_33C3, 2,000,000 baud, 55 AA protocol)
    // =========================================================================
    class SerialDriver : IDisposable
    {
        SerialPort port;
        public string PortName { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Angle { get; private set; }
        public double Version { get; private set; }
        public string Model { get; private set; }
        public string LastError { get; private set; }
        DateTime lastKeepAlive;
        static DateTime lastUsbHealUtc = DateTime.MinValue;
        static ImageCodecInfo jpegCodec;
        int jpegQuality = 72;

        public bool IsConnected { get { return port != null && port.IsOpen; } }
        public int DefaultRotate { get { return (Angle == 90 || Angle == 270) ? Angle : 0; } }

        public SerialDriver()
        {
            Width = 480;
            Height = 480;
            Angle = 270;
            Version = 4.5;
        }

        public bool Connect(string configPort)
        {
            Disconnect(false);
            string com = (string.IsNullOrEmpty(configPort) || configPort.Equals("auto", StringComparison.OrdinalIgnoreCase))
                ? FindPort(null) : configPort;
            if (string.IsNullOrEmpty(com))
            {
                if (TryAutoHealUsbDevice())
                    com = (string.IsNullOrEmpty(configPort) || configPort.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        ? FindPort(null) : configPort;
            }
            if (string.IsNullOrEmpty(com))
            {
                LastError = "Lovingcool screen not found";
                return false;
            }

            PortName = com;
            port = new SerialPort(com, 2000000)
            {
                DtrEnable = true,
                ReadTimeout = 150,
                WriteTimeout = 4000
            };

            try
            {
                port.Open();
            }
            catch (UnauthorizedAccessException)
            {
                LastError = com + " busy (close official Lovingcool app)";
                port.Dispose();
                port = null;
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                port.Dispose();
                port = null;
                return false;
            }

            Thread.Sleep(250);
            port.Write(new byte[] { 0xFF, 0xD9, 0xFF, 0xD9 }, 0, 4);
            port.Write(new byte[] { 0, 0, 0, 0 }, 0, 4);
            try { SendCommand(0x21); } catch { }
            Thread.Sleep(150);
            port.DiscardInBuffer();

            string json = Query(0x06);
            if (json == null)
            {
                // Firmware may have been mid-frame from an abrupt kill; let RX timeout expire then resync
                Thread.Sleep(2000);
                try
                {
                    port.Write(new byte[] { 0xFF, 0xD9, 0xFF, 0xD9 }, 0, 4);
                    SendCommand(0x21);
                    Thread.Sleep(150);
                    port.DiscardInBuffer();
                    json = Query(0x06);
                }
                catch { }
            }
            if (json != null)
            {
                Width = JsonInt(json, "width", 480);
                Height = JsonInt(json, "height", 480);
                Angle = JsonInt(json, "angle", 270);
                Model = JsonStr(json, "model") ?? "";
                string verStr = JsonStr(json, "version") ?? "4.5";
                double v;
                if (double.TryParse(verStr, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) Version = v;
                NullLog.Write(string.Format("Lovingcool {0} synced ({1}x{2} v{3} angle={4})", com, Width, Height, Version, Angle));
            }
            else
            {
                NullLog.Write("Lovingcool " + com + " opened (no 0x06 reply, forcing stream mode)");
            }

            SendCommand(0x11); // Enter live streaming mode
            lastKeepAlive = DateTime.UtcNow;
            return true;
        }

        static bool TryAutoHealUsbDevice()
        {
            if ((DateTime.UtcNow - lastUsbHealUtc).TotalSeconds < 20.0) return false;
            lastUsbHealUtc = DateTime.UtcNow;
            string instanceId = null;
            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                {
                    if (usb != null)
                    {
                        foreach (string dev in usb.GetSubKeyNames())
                        {
                            if (!dev.StartsWith("VID_33C3", StringComparison.OrdinalIgnoreCase)) continue;
                            using (RegistryKey dk = usb.OpenSubKey(dev))
                            {
                                if (dk == null) continue;
                                foreach (string inst in dk.GetSubKeyNames())
                                {
                                    instanceId = @"USB\" + dev + @"\" + inst;
                                    break;
                                }
                            }
                            if (instanceId != null) break;
                        }
                    }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(instanceId)) return false;

            try
            {
                NullLog.Write("Lovingcool USB auto-heal: restarting " + instanceId);
                var psi = new ProcessStartInfo("pnputil.exe", "/restart-device \"" + instanceId + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.WaitForExit(8000);
                        NullLog.Write("Lovingcool USB auto-heal exit=" + p.ExitCode);
                    }
                }
                Thread.Sleep(1500);
                return true;
            }
            catch (Exception ex)
            {
                NullLog.Write("Lovingcool USB auto-heal failed: " + ex.Message);
                return false;
            }
        }

        public void SendFrame(Bitmap bmp, int rotate, bool fastMode = false)
        {
            if (!IsConnected) return;

            int r = ((rotate % 360) + 360) % 360;
            int maxBytes = fastMode
                ? (Version > 2.8 ? 14 * 1024 : 13 * 1024)
                : (Version > 2.8 ? 48 * 1024 : 36 * 1024);
            int maxQuality = fastMode ? 64 : 88;
            if (jpegQuality > maxQuality) jpegQuality = maxQuality;
            byte[] jpeg;
            if (r != 0)
            {
                // Rotate a copy so caller's frame stays unrotated for transitions
                using (var rotated = new Bitmap(bmp))
                {
                    if (r == 90) rotated.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    else if (r == 180) rotated.RotateFlip(RotateFlipType.Rotate180FlipNone);
                    else if (r == 270) rotated.RotateFlip(RotateFlipType.Rotate270FlipNone);
                    jpeg = EncodeJpeg(rotated, maxBytes, maxQuality, ref jpegQuality);
                }
            }
            else
            {
                jpeg = EncodeJpeg(bmp, maxBytes, maxQuality, ref jpegQuality);
            }
            byte[] packet = WrapFrame(jpeg);

            if ((DateTime.UtcNow - lastKeepAlive).TotalMilliseconds >= 1500)
            {
                SendCommand(0x11);
                lastKeepAlive = DateTime.UtcNow;
            }

            port.Write(packet, 0, packet.Length);
            if (port.BytesToRead > 0) port.DiscardInBuffer();
        }

        byte[] WrapFrame(byte[] jpeg)
        {
            if (Version <= 2.8) return jpeg;
            byte[] f = new byte[jpeg.Length + 6];
            BitConverter.GetBytes(jpeg.Length).CopyTo(f, 0);
            System.Buffer.BlockCopy(jpeg, 0, f, 4, jpeg.Length);
            int sum = 0;
            for (int i = 0; i < f.Length - 2; i++) sum += f[i];
            f[f.Length - 2] = (byte)sum;
            f[f.Length - 1] = (byte)(sum >> 8);
            return f;
        }

        static byte[] EncodeJpeg(Bitmap bmp, int maxBytes, int maxQuality, ref int quality)
        {
            if (jpegCodec == null)
            {
                foreach (var c in ImageCodecInfo.GetImageEncoders())
                    if (c.MimeType == "image/jpeg") { jpegCodec = c; break; }
            }
            int startQ = Math.Min(maxQuality, Math.Max(42, quality));
            for (int q = startQ; q >= 38; q -= 6)
            {
                using (var ms = new MemoryStream())
                using (var ep = new EncoderParameters(1))
                {
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q);
                    bmp.Save(ms, jpegCodec, ep);
                    if (ms.Length <= maxBytes || q <= 42)
                    {
                        quality = Math.Min(maxQuality, q + 3);
                        return ms.ToArray();
                    }
                }
            }
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        void SendCommand(byte cmd)
        {
            byte[] b = new byte[7];
            b[0] = 0x55; b[1] = 0xAA; b[2] = 7; b[3] = 0; b[4] = cmd;
            int sum = 0;
            for (int i = 0; i < 5; i++) sum += b[i];
            b[5] = (byte)sum; b[6] = (byte)(sum >> 8);
            port.Write(b, 0, b.Length);
        }

        string Query(byte cmd)
        {
            SendCommand(cmd);
            var buf = new List<byte>();
            var deadline = DateTime.UtcNow.AddMilliseconds(1200);
            byte[] chunk = new byte[1024];
            while (DateTime.UtcNow < deadline)
            {
                int n = 0;
                try { n = port.Read(chunk, 0, chunk.Length); } catch (TimeoutException) { }
                for (int i = 0; i < n; i++) buf.Add(chunk[i]);
                string text = Encoding.UTF8.GetString(buf.ToArray());
                int a = text.IndexOf('{'), z = text.LastIndexOf('}');
                if (a >= 0 && z > a) return text.Substring(a, z - a + 1);
            }
            return null;
        }

        static string JsonStr(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(?:\"([^\"]*)\"|([-0-9.]+))");
            if (!m.Success) return null;
            return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        }

        static int JsonInt(string json, string key, int def)
        {
            double d;
            string s = JsonStr(json, key);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? (int)d : def;
        }

        public static string FindPort(string preferred)
        {
            var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(preferred) && !preferred.Equals("auto", StringComparison.OrdinalIgnoreCase) && present.Contains(preferred))
                return preferred;

            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                {
                    if (usb != null)
                    {
                        foreach (string dev in usb.GetSubKeyNames())
                        {
                            if (!dev.StartsWith("VID_33C3", StringComparison.OrdinalIgnoreCase)) continue;
                            using (RegistryKey dk = usb.OpenSubKey(dev))
                            {
                                if (dk == null) continue;
                                foreach (string inst in dk.GetSubKeyNames())
                                {
                                    using (RegistryKey p = dk.OpenSubKey(inst + @"\Device Parameters"))
                                    {
                                        if (p == null) continue;
                                        string portName = p.GetValue("PortName") as string;
                                        if (!string.IsNullOrEmpty(portName) && present.Contains(portName))
                                            return portName;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return present.Contains("COM5") ? "COM5" : null;
        }

        public void Disconnect(bool appExiting)
        {
            if (port == null) return;
            try
            {
                if (appExiting && port.IsOpen)
                {
                    if (Version >= 2.8) port.Write(new byte[] { 0xFF, 0xD9, 0xFF, 0xD9 }, 0, 4);
                    if (Version >= 3.1) SendCommand(0x21);
                    Thread.Sleep(80);
                }
            }
            catch { }
            finally
            {
                try { port.Dispose(); } catch { }
                port = null;
            }
        }

        public void Dispose() { Disconnect(true); }
    }

    // =========================================================================
    // HARDWARE SENSORS + FOREGROUND GAME DETECTOR
    // =========================================================================
    class HardwareSensors : IDisposable
    {
        public string CpuName = "AMD RYZEN 5 5600";
        public string CpuShortName = "5600";
        public string GpuName = "GPU";
        public string GpuShortName = "GPU";
        public float CpuLoad;
        public float CpuTemp;
        public float CpuPower;
        public float CpuGhz = 4.4f;
        public string PawnStatus = "Not initialized";
        public float GpuLoad;
        public float GpuTemp;
        public float GpuHotspot;
        public float GpuPower;
        public float GpuClockMHz;
        public float RamUsedGb;
        public float RamTotalGb;
        public float RamPercent;
        public float NetDownKbps;
        public float NetUpKbps;
        public float DiskReadMbps;
        public float DiskWriteMbps;
        public readonly WeatherFetcher Weather = new WeatherFetcher();

        IntPtr pdhIoQuery = IntPtr.Zero;
        IntPtr pdhNetRx = IntPtr.Zero;
        IntPtr pdhNetTx = IntPtr.Zero;
        IntPtr pdhDiskRead = IntPtr.Zero;
        IntPtr pdhDiskWrite = IntPtr.Zero;
        bool pdhIoPrimed;

        // Gaming telemetry
        public bool IsForegroundGame;
        public bool IsGameProcessActive;
        public string GameTitle = "ACTIVE GAME";
        public DateTime GameStartTime = DateTime.UtcNow;
        public float GameFps;
        public string EtwStatus = "init";
        public long EtwEventCount { get { return etwFps != null ? etwFps.EventCount : 0L; } }
        public string EtwDebug { get { return etwFps != null ? etwFps.LastDebug : ""; } }
        public int ActiveGamePid { get { return activeGamePid; } }
        public readonly object HistoryLock = new object();
        public readonly List<float> FpsHistory = new List<float>();
        public readonly List<float> CpuHistory = new List<float>();
        public readonly List<float> GpuHistory = new List<float>();

        public float[] GetFpsHistorySnapshot() { lock (HistoryLock) return FpsHistory.ToArray(); }
        public float[] GetCpuHistorySnapshot() { lock (HistoryLock) return CpuHistory.ToArray(); }
        public float[] GetGpuHistorySnapshot() { lock (HistoryLock) return GpuHistory.ToArray(); }

        EtwFpsTracker etwFps;
        readonly List<int> etwFpsWindow = new List<int>();
        readonly Dictionary<int, bool> pidNonGameCache = new Dictionary<int, bool>();
        DateTime lastPidCacheClear = DateTime.UtcNow;

        string lastGameProc = "";
        int activeGamePid;
        string activeGameTitle = "ACTIVE GAME";
        DateTime lastGameScan = DateTime.MinValue;
        int baseCpuMaxMhz;
        IntPtr pdhCpuQuery = IntPtr.Zero;
        IntPtr pdhCpuPerfCounter = IntPtr.Zero;
        bool pdhCpuPrimed;
        ulong prevIdle, prevKernel, prevUser;
        IntPtr adlCtx = IntPtr.Zero;
        int adlAdapter = -1;
        bool nvmlInitialized;
        IntPtr nvmlDevice = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        struct nvmlUtilization_t
        {
            public uint gpu;
            public uint memory;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlInit_v2();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlShutdown();
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out nvmlUtilization_t utilization);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);
        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMHz);

        public static string FormatGpuBadge(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "GPU";
            string s = fullName.Trim();
            string[] prefixes = {
                "NVIDIA GeForce ", "NVIDIA ", "AMD Radeon(TM) ", "AMD Radeon ",
                "Radeon(TM) ", "Radeon ", "Intel(R) ", "Intel "
            };
            for (int i = 0; i < prefixes.Length; i++)
            {
                if (s.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(prefixes[i].Length).Trim();
                    break;
                }
            }
            s = Regex.Replace(s, @"\s+", " ").ToUpperInvariant();
            return s.Length > 0 ? s : "GPU";
        }

        public static string DetectGpuNameFromRegistry()
        {
            try
            {
                using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (root == null) return null;
                    string fallback = null;
                    foreach (string sub in root.GetSubKeyNames())
                    {
                        if (sub.Length != 4) continue;
                        using (var k = root.OpenSubKey(sub))
                        {
                            if (k == null) continue;
                            string desc = k.GetValue("DriverDesc") as string;
                            if (string.IsNullOrWhiteSpace(desc)) continue;
                            string low = desc.ToLowerInvariant();
                            if (low.Contains("microsoft basic") || low.Contains("virtual") || low.Contains("parsec") || low.Contains("spacedesk"))
                                continue;
                            if (low.Contains("nvidia") || low.Contains("geforce") || low.Contains("radeon") || low.Contains("arc"))
                                return desc.Trim();
                            if (fallback == null) fallback = desc.Trim();
                        }
                    }
                    return fallback;
                }
            }
            catch { return null; }
        }

        public static string DetectGpuShortName()
        {
            string reg = DetectGpuNameFromRegistry();
            return FormatGpuBadge(reg);
        }

        static void DetectCpuNames(out string fullName, out string shortName)
        {
            fullName = "CPU";
            shortName = "CPU";
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (k == null) return;
                    string raw = k.GetValue("ProcessorNameString") as string;
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    string s = Regex.Replace(raw.Trim(), @"\s+6-Core Processor|\s+\d+-Core Processor|\(R\)|\(TM\)|CPU\s*@.*$", "", RegexOptions.IgnoreCase).Trim();
                    s = Regex.Replace(s, @"\s+", " ").ToUpperInvariant();
                    if (s.Length > 0) fullName = s;

                    Match m = Regex.Match(s, @"\b([0-9]{4,5}[A-Z0-9]*|I[3579]-[0-9A-Z]+)\b");
                    if (m.Success) shortName = m.Groups[1].Value;
                    else shortName = s.Length > 10 ? s.Substring(0, 10) : s;
                }
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);

        public delegate IntPtr ADL_Main_Memory_Alloc(int size);
        static readonly ADL_Main_Memory_Alloc AdlAllocDelegate = AllocAdl;
        static IntPtr AllocAdl(int size) { return Marshal.AllocHGlobal(size); }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Create(ADL_Main_Memory_Alloc callback, int enumConnectedAdapters, out IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Main_Control_Destroy(IntPtr context);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

        [StructLayout(LayoutKind.Sequential)]
        struct ADLPMLogDataOutput
        {
            public int size;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)]
            public int[] sensors;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, out ADLPMLogDataOutput output);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_FrameMetrics_Caps(IntPtr context, int adapterIndex, out int supported);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_FrameMetrics_Start(IntPtr context, int adapterIndex, int displayIndex);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_FrameMetrics_Get(IntPtr context, int adapterIndex, int displayIndex, out float fps);
        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int ADL2_Adapter_FrameMetrics_Stop(IntPtr context, int adapterIndex, int displayIndex);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);
        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
        [DllImport("kernel32.dll")]
        static extern bool ReleaseMutex(IntPtr hMutex);

        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_open(out IntPtr handle);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_load(IntPtr handle, byte[] blob, IntPtr size);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        static extern int pawnio_execute(IntPtr handle, string name, ulong[] inBuf, IntPtr inSize, ulong[] outBuf, IntPtr outSize, out IntPtr returnSize);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_close(IntPtr handle);

        [DllImport("powrprof.dll")]
        static extern uint CallNtPowerInformation(int InformationLevel, IntPtr InputBuffer, uint InputBufferLength, IntPtr OutputBuffer, uint OutputBufferLength);

        [DllImport("pdh.dll")]
        static extern int PdhOpenQuery(string dataSource, IntPtr userData, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern int PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);
        [DllImport("pdh.dll")]
        static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")]
        static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);
        [DllImport("pdh.dll")]
        static extern int PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Sequential)]
        struct PDH_FMT_COUNTERVALUE
        {
            public uint CStatus;
            public int pad;
            public double doubleValue;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PDH_FMT_COUNTERVALUE_ITEM
        {
            public IntPtr szName;
            public uint CStatus;
            public int pad;
            public double doubleValue;
        }

        public float WallpaperGpuLoad;
        public float EffectiveGameGpuLoad
        {
            get
            {
                if (IsForegroundGame) return GpuLoad;
                return Math.Max(0f, GpuLoad - WallpaperGpuLoad);
            }
        }

        IntPtr pawnHandle = IntPtr.Zero;
        bool isIntelCpu;
        int intelTjMax = 100;
        double energyUnitJoules;
        uint lastCpuEnergy;
        DateTime lastCpuEnergyTime = DateTime.MinValue;
        bool adlFrameMetricsStarted;
        readonly List<int> adlFpsWindow = new List<int>();
        IntPtr pdhQuery = IntPtr.Zero;
        IntPtr pdhGpuCounter = IntPtr.Zero;
        DateTime lastWallpaperPidScan = DateTime.MinValue;
        DateTime lastWallpaperSample = DateTime.MinValue;
        string lastWallpaperPidSig = "";
        readonly HashSet<int> wallpaperPids = new HashSet<int>();

        static readonly string[] WallpaperProcNames =
        {
            "wallpaper64", "wallpaper32", "webwallpaper64", "webwallpaper32", "edgewallpaper64"
        };

        static readonly HashSet<string> NonGameProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "dwm", "searchhost", "searchapp", "shellexperiencehost", "startmenuexperiencehost",
            "applicationframehost", "lockapp", "logonui", "consent", "screenclippinghost", "snippingtool",
            "textinputhost", "systemsettings", "widgets", "widgetservice", "gamebar", "gamebarftserver", "xboxgamebar",
            "taskmgr", "cmd", "powershell", "pwsh", "windowsterminal",
            "chrome", "brave", "msedge", "msedgewebview2", "firefox", "opera", "vivaldi", "zen", "arc", "waterfox", "librewolf", "floorp", "thorium",
            "spotify", "discord", "telegram", "whatsapp", "line", "zoom", "slack", "teams", "ms-teams",
            "foobar2000", "musicbee", "vlc", "mpv", "potplayermini64", "mpc-hc64", "mpc-be64",
            "stremio", "netflix", "jellyfin", "plex", "photos", "microsoft.photos", "video.ui", "wmplayer",
            "steamwebhelper", "steam", "epicgameslauncher", "epicwebhelper", "riotclientservices", "riotclientux",
            "riotclientuxrender", "hoyoplay", "kuro_launcher", "launcher",
            "antigravity", "code", "devenv", "notepad", "winword", "excel", "powerpnt", "acrobat",
            "photoshop", "premiere", "blender", "capcut", "resolve", "electron",
            "lovingcool_lcd", "trofeo_lcd", "nullhud", "nullbeat", "trofeo_lcd_core", "trofeo_config",
            "lcdwall", "signalrgb", "signalrgblauncher", "fluentflyout", "twinkle tray", "icue", "icue launcher",
            "radeonsoftware", "amdrsserv", "nvcontainer", "nvdisplay.container", "nvidia overlay", "nvidia share",
            "presentmonservice", "openrgb", "drgb", "obs64", "obs32", "sharex", "phoneexperiencehost",
            "wallpaper64", "wallpaper32", "webwallpaper64", "webwallpaper32",
            "edgewallpaper64", "wallpaperservice64", "wallpaperui"
        };

        static readonly HashSet<string> KnownGameProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "robloxplayerbeta", "valorant-win64-shipping", "valorant", "league of legends",
            "cs2", "dota2", "r5apex", "overwatch", "fortniteclient-win64-shipping", "genshinimpact",
            "starrail", "zenlesszonezero", "wuthering waves", "wutheringwaves", "client-win64-shipping",
            "eldenring", "cyberpunk2077",
            "baldur's gate 3", "bg3", "bg3_dx11", "helldivers2", "palworld-win64-shipping",
            "minecraft", "javaw", "gta5", "rdr2", "RocketLeague", "DeadByDaylight-Win64-Shipping",
            "pubg", "TslGame", "Warframe.x64", "PathOfExileSteam", "destiny2"
        };

        public HardwareSensors()
        {
            DetectCpuNames(out CpuName, out CpuShortName);

            try
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out pdhIoQuery) == 0)
                {
                    PdhAddEnglishCounterW(pdhIoQuery, @"\Network Interface(*)\Bytes Received/sec", IntPtr.Zero, out pdhNetRx);
                    PdhAddEnglishCounterW(pdhIoQuery, @"\Network Interface(*)\Bytes Sent/sec", IntPtr.Zero, out pdhNetTx);
                    PdhAddEnglishCounterW(pdhIoQuery, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec", IntPtr.Zero, out pdhDiskRead);
                    PdhAddEnglishCounterW(pdhIoQuery, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", IntPtr.Zero, out pdhDiskWrite);
                    PdhCollectQueryData(pdhIoQuery);
                    pdhIoPrimed = true;
                }
            }
            catch { CloseIoPdh(); }

            try
            {
                if (ADL2_Main_Control_Create(AdlAllocDelegate, 1, out adlCtx) == 0)
                {
                    int n;
                    if (ADL2_Adapter_NumberOfAdapters_Get(adlCtx, out n) == 0)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            ADLPMLogDataOutput pm;
                            if (ADL2_New_QueryPMLogData_Get(adlCtx, i, out pm) == 0 && pm.sensors[8 * 2] != 0)
                            {
                                adlAdapter = i;
                                int sup;
                                if (ADL2_Adapter_FrameMetrics_Caps(adlCtx, adlAdapter, out sup) == 0 && sup != 0)
                                {
                                    if (ADL2_Adapter_FrameMetrics_Start(adlCtx, adlAdapter, 0) == 0)
                                        adlFrameMetricsStarted = true;
                                }
                                break;
                            }
                        }
                    }
                }
            }
            catch { adlCtx = IntPtr.Zero; }

            // Initialize NVIDIA NVML if no AMD ADL2 adapter is active
            if (adlAdapter < 0)
            {
                try
                {
                    if (nvmlInit_v2() == 0)
                    {
                        nvmlInitialized = true;
                        IntPtr dev;
                        if (nvmlDeviceGetHandleByIndex_v2(0, out dev) == 0 && dev != IntPtr.Zero)
                        {
                            nvmlDevice = dev;
                            var nb = new StringBuilder(128);
                            if (nvmlDeviceGetName(nvmlDevice, nb, (uint)nb.Capacity) == 0 && nb.Length > 0)
                                GpuName = nb.ToString().Trim();
                        }
                    }
                }
                catch { nvmlDevice = IntPtr.Zero; }
            }

            if (GpuName == "GPU")
            {
                string regGpu = DetectGpuNameFromRegistry();
                if (!string.IsNullOrWhiteSpace(regGpu)) GpuName = regGpu;
            }
            GpuShortName = FormatGpuBadge(GpuName);

            // Initialize real CPU base clock + boost frequency PDH counter
            baseCpuMaxMhz = ReadPowerInfoMaxMhz();
            if (baseCpuMaxMhz > 0) CpuGhz = baseCpuMaxMhz / 1000f;
            try
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out pdhCpuQuery) == 0 &&
                    PdhAddEnglishCounterW(pdhCpuQuery, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out pdhCpuPerfCounter) == 0)
                {
                    PdhCollectQueryData(pdhCpuQuery);
                    pdhCpuPrimed = true;
                }
                else
                {
                    CloseCpuFreqPdh();
                }
            }
            catch { CloseCpuFreqPdh(); }

            // Initialize PawnIO for Intel Core (IntelMSR.bin) or AMD Ryzen (AMDFamily17.bin) CPU Temp & Power
            isIntelCpu = !string.IsNullOrEmpty(CpuName) && CpuName.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
            try
            {
                string modFile = isIntelCpu ? "IntelMSR.bin" : "AMDFamily17.bin";
                string binPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, modFile);
                if (!File.Exists(binPath)) binPath = isIntelCpu ? AppPaths.IntelBinPath : AppPaths.AmdBinPath;
                if (File.Exists(binPath))
                {
                    byte[] blob = File.ReadAllBytes(binPath);
                    IntPtr h;
                    int hrOpen = pawnio_open(out h);
                    if (hrOpen >= 0 && h != IntPtr.Zero)
                    {
                        int hrLoad = pawnio_load(h, blob, (IntPtr)blob.Length);
                        if (hrLoad >= 0)
                        {
                            pawnHandle = h;
                            ulong[] outMsr = new ulong[1];
                            IntPtr retSz;
                            if (isIntelCpu)
                            {
                                // MSR_TEMPERATURE_TARGET (0x1A2) -> TjMax
                                if (pawnio_execute(pawnHandle, "ioctl_read_msr", new ulong[] { 0x1A2UL }, (IntPtr)1, outMsr, (IntPtr)1, out retSz) >= 0)
                                {
                                    int tj = (int)((outMsr[0] >> 16) & 0xFFUL);
                                    if (tj >= 70 && tj <= 125) intelTjMax = tj;
                                }
                                // MSR_RAPL_POWER_UNIT (0x606) -> Energy Status Units
                                int hrUnit = pawnio_execute(pawnHandle, "ioctl_read_msr", new ulong[] { 0x606UL }, (IntPtr)1, outMsr, (IntPtr)1, out retSz);
                                if (hrUnit >= 0)
                                {
                                    int esu = (int)((outMsr[0] >> 8) & 0x1FUL);
                                    energyUnitJoules = Math.Pow(0.5, esu);
                                }
                                PawnStatus = string.Format("OK Intel (TjMax={0}C, unitHr=0x{1:X8})", intelTjMax, hrUnit);
                            }
                            else
                            {
                                ulong[] inMsr = { 0xC0010299UL };
                                int hrUnit = pawnio_execute(pawnHandle, "ioctl_read_msr", inMsr, (IntPtr)1, outMsr, (IntPtr)1, out retSz);
                                if (hrUnit >= 0)
                                {
                                    int esu = (int)((outMsr[0] >> 8) & 0x1FUL);
                                    energyUnitJoules = Math.Pow(0.5, esu);
                                }
                                PawnStatus = string.Format("OK (unitHr=0x{0:X8})", hrUnit);
                            }
                        }
                        else
                        {
                            PawnStatus = string.Format("pawnio_load failed 0x{0:X8}", hrLoad);
                            pawnio_close(h);
                        }
                    }
                    else
                    {
                        PawnStatus = string.Format("pawnio_open failed 0x{0:X8}", hrOpen);
                    }
                }
                else
                {
                    PawnStatus = modFile + " not found";
                }
            }
            catch (Exception ex) { pawnHandle = IntPtr.Zero; PawnStatus = "ERR: " + ex.Message; }

            for (int i = 0; i < 60; i++)
            {
                CpuHistory.Add(0);
                GpuHistory.Add(0);
                FpsHistory.Add(0);
            }

            // Initialize universal Windows ETW Present FPS tracker (works on NVIDIA, AMD, and Intel GPUs)
            try
            {
                etwFps = new EtwFpsTracker();
                EtwStatus = etwFps.Start();
            }
            catch (Exception ex)
            {
                EtwStatus = "ERR: " + ex.Message;
            }
        }

        public void Update()
        {
            // 1. CPU Load via GetSystemTimes
            ulong idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                ulong idleDiff = idle - prevIdle;
                ulong totalDiff = (kernel - prevKernel) + (user - prevUser);
                prevIdle = idle; prevKernel = kernel; prevUser = user;
                if (totalDiff > 0)
                {
                    float busy = (float)(totalDiff - idleDiff) * 100f / totalDiff;
                    CpuLoad = Math.Max(0f, Math.Min(100f, busy));
                }
            }

            CpuGhz = ReadRealCpuGhz();

            // 1b. Intel Core / AMD Ryzen CPU Temp & Power via PawnIO
            if (pawnHandle != IntPtr.Zero)
            {
                try
                {
                    if (isIntelCpu)
                    {
                        ulong[] outMsr = new ulong[1];
                        IntPtr retSz;
                        // IA32_PACKAGE_THERM_STATUS (0x1B1), fallback IA32_THERM_STATUS (0x19C)
                        int hrT = pawnio_execute(pawnHandle, "ioctl_read_msr", new ulong[] { 0x1B1UL }, (IntPtr)1, outMsr, (IntPtr)1, out retSz);
                        if (hrT < 0 || ((outMsr[0] >> 16) & 0x7FUL) == 0)
                            hrT = pawnio_execute(pawnHandle, "ioctl_read_msr", new ulong[] { 0x19CUL }, (IntPtr)1, outMsr, (IntPtr)1, out retSz);
                        if (hrT >= 0)
                        {
                            int dist = (int)((outMsr[0] >> 16) & 0x7FUL);
                            float tc = intelTjMax - dist;
                            if (tc > 0f && tc < 130f) CpuTemp = tc;
                            PawnStatus = string.Format("OK Intel (Temp={0:0.0}C)", CpuTemp);
                        }
                        else
                        {
                            PawnStatus = string.Format("intel msr err 0x{0:X8}", hrT);
                        }

                        if (energyUnitJoules > 0)
                        {
                            if (pawnio_execute(pawnHandle, "ioctl_read_msr", new ulong[] { 0x611UL }, (IntPtr)1, outMsr, (IntPtr)1, out retSz) >= 0)
                            {
                                uint curEnergy = (uint)(outMsr[0] & 0xFFFFFFFFUL);
                                DateTime now = DateTime.UtcNow;
                                if (lastCpuEnergyTime != DateTime.MinValue)
                                {
                                    double dt = (now - lastCpuEnergyTime).TotalSeconds;
                                    if (dt >= 0.15)
                                    {
                                        uint delta = unchecked(curEnergy - lastCpuEnergy);
                                        double watts = (delta * energyUnitJoules) / dt;
                                        if (watts >= 0 && watts < 420) CpuPower = (float)watts;
                                        lastCpuEnergy = curEnergy;
                                        lastCpuEnergyTime = now;
                                    }
                                }
                                else
                                {
                                    lastCpuEnergy = curEnergy;
                                    lastCpuEnergyTime = now;
                                }
                            }
                        }
                    }
                    else
                    {
                        IntPtr mtx = CreateMutexW(IntPtr.Zero, false, "Global\\Access_PCI");
                        bool ownsMutex = false;
                        if (mtx != IntPtr.Zero)
                        {
                            uint wr = WaitForSingleObject(mtx, 200);
                            ownsMutex = (wr == 0u || wr == 0x80u);
                        }
                        try
                        {
                            ulong[] inSmn = { 0x59800UL };
                            ulong[] outSmn = new ulong[1];
                            IntPtr retSz;
                            int hrSmn = pawnio_execute(pawnHandle, "ioctl_read_smn", inSmn, (IntPtr)1, outSmn, (IntPtr)1, out retSz);
                            if (hrSmn >= 0)
                            {
                                uint raw = (uint)outSmn[0];
                                bool rangeSel = (raw & 0x00080000u) != 0;
                                bool tjSel = (raw & 0x00030000u) == 0x00030000u;
                                int milliC = (int)(raw >> 21) * 125;
                                if (rangeSel || tjSel) milliC -= 49000;
                                float tc = milliC / 1000f;
                                if (tc > 0f && tc < 130f) CpuTemp = tc;
                                PawnStatus = string.Format("OK (Temp={0:0.0}C)", CpuTemp);
                            }
                            else
                            {
                                PawnStatus = string.Format("smn err 0x{0:X8}", hrSmn);
                            }
                        }
                        finally
                        {
                            if (ownsMutex) ReleaseMutex(mtx);
                            if (mtx != IntPtr.Zero) CloseHandle(mtx);
                        }

                        if (energyUnitJoules > 0)
                        {
                            ulong[] inMsr = { 0xC001029BUL };
                            ulong[] outMsr = new ulong[1];
                            IntPtr retSz;
                            if (pawnio_execute(pawnHandle, "ioctl_read_msr", inMsr, (IntPtr)1, outMsr, (IntPtr)1, out retSz) >= 0)
                            {
                                uint curEnergy = (uint)(outMsr[0] & 0xFFFFFFFFUL);
                                DateTime now = DateTime.UtcNow;
                                if (lastCpuEnergyTime != DateTime.MinValue)
                                {
                                    double dt = (now - lastCpuEnergyTime).TotalSeconds;
                                    if (dt >= 0.15)
                                    {
                                        uint delta = unchecked(curEnergy - lastCpuEnergy);
                                        double watts = (delta * energyUnitJoules) / dt;
                                        if (watts >= 0 && watts < 300) CpuPower = (float)watts;
                                        lastCpuEnergy = curEnergy;
                                        lastCpuEnergyTime = now;
                                    }
                                }
                                else
                                {
                                    lastCpuEnergy = curEnergy;
                                    lastCpuEnergyTime = now;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. RAM via GlobalMemoryStatusEx
            MEMORYSTATUSEX mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            if (GlobalMemoryStatusEx(ref mem))
            {
                RamTotalGb = mem.ullTotalPhys / (1024f * 1024f * 1024f);
                RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024f * 1024f * 1024f);
                RamPercent = mem.dwMemoryLoad;
            }

            // 3. AMD GPU via ADL2 PMLog
            float driverFps = 0f;
            if (adlCtx != IntPtr.Zero && adlAdapter >= 0)
            {
                try
                {
                    ADLPMLogDataOutput pm;
                    if (ADL2_New_QueryPMLogData_Get(adlCtx, adlAdapter, out pm) == 0)
                    {
                        if (pm.sensors[1 * 2] != 0) GpuClockMHz = pm.sensors[1 * 2 + 1];
                        if (pm.sensors[8 * 2] != 0) GpuTemp = pm.sensors[8 * 2 + 1];
                        if (pm.sensors[19 * 2] != 0) GpuLoad = pm.sensors[19 * 2 + 1];
                        if (pm.sensors[23 * 2] != 0) GpuPower = pm.sensors[23 * 2 + 1];
                        if (pm.sensors[27 * 2] != 0) GpuHotspot = pm.sensors[27 * 2 + 1];
                    }
                    if (adlFrameMetricsStarted)
                    {
                        float fmFps;
                        if (ADL2_Adapter_FrameMetrics_Get(adlCtx, adlAdapter, 0, out fmFps) == 0 && fmFps > 0f && fmFps <= 1500f)
                        {
                            adlFpsWindow.Add((int)Math.Round(fmFps));
                            if (adlFpsWindow.Count > 5) adlFpsWindow.RemoveAt(0);
                            var sorted = new List<int>(adlFpsWindow);
                            sorted.Sort();
                            driverFps = sorted[sorted.Count / 2];
                        }
                        else
                        {
                            adlFpsWindow.Clear();
                        }
                    }
                }
                catch { }
            }
            else if (nvmlDevice != IntPtr.Zero)
            {
                try
                {
                    uint temp;
                    if (nvmlDeviceGetTemperature(nvmlDevice, 0, out temp) == 0) GpuTemp = temp;
                    nvmlUtilization_t util;
                    if (nvmlDeviceGetUtilizationRates(nvmlDevice, out util) == 0) GpuLoad = util.gpu;
                    uint mw;
                    if (nvmlDeviceGetPowerUsage(nvmlDevice, out mw) == 0) GpuPower = mw / 1000f;
                    uint clk;
                    if (nvmlDeviceGetClockInfo(nvmlDevice, 0, out clk) == 0) GpuClockMHz = clk;
                    GpuHotspot = 0f;
                }
                catch { }
            }

            // 4. Exclude Wallpaper Engine GPU load from desktop gaming-mode triggers
            UpdateWallpaperGpuLoad();

            // 5. Detect Foreground Game & Window Title
            DetectForegroundGame();

            // 6. Read exact live FPS from RTSS, AMD ADL2 FrameMetrics, or universal Windows ETW Present trace
            bool allowFps = IsForegroundGame || IsGameProcessActive || EffectiveGameGpuLoad >= 15f;
            float rtssFps = allowFps ? ReadRtssFps() : 0f;
            float etwRawFps = (allowFps && etwFps != null) ? etwFps.GetFps(activeGamePid, IsPidExcludedForFps) : 0f;
            if (etwRawFps > 0f && etwRawFps <= 1500f)
            {
                etwFpsWindow.Add((int)Math.Round(etwRawFps));
                if (etwFpsWindow.Count > 3) etwFpsWindow.RemoveAt(0);
                var sorted = new List<int>(etwFpsWindow);
                sorted.Sort();
                etwRawFps = sorted[sorted.Count / 2];
            }
            else if (!allowFps)
            {
                etwFpsWindow.Clear();
            }

            if (allowFps && rtssFps > 0f)
            {
                GameFps = rtssFps;
            }
            else if (allowFps && driverFps > 0f)
            {
                GameFps = driverFps;
            }
            else if (allowFps && etwRawFps > 0f)
            {
                GameFps = etwRawFps;
            }
            else
            {
                GameFps = 0f;
            }

            // 7. Sample Network & Disk I/O via PDH
            UpdateIoMetrics();
            if (!IsForegroundGame && EffectiveGameGpuLoad < 20f && GameFps <= 0f)
            {
                GameTitle = "ACTIVE GAME";
                lastGameProc = "";
            }

            lock (HistoryLock)
            {
                if (CpuHistory.Count >= 60) CpuHistory.RemoveAt(0);
                CpuHistory.Add(CpuLoad);

                if (GpuHistory.Count >= 60) GpuHistory.RemoveAt(0);
                GpuHistory.Add(GpuLoad);

                if (FpsHistory.Count >= 60) FpsHistory.RemoveAt(0);
                FpsHistory.Add(GameFps);
            }
        }

        void DetectForegroundGame()
        {
            IsForegroundGame = false;
            if (activeGamePid > 0)
            {
                try
                {
                    using (Process gp = Process.GetProcessById(activeGamePid))
                    {
                        bool stillOpen = !gp.HasExited && !IsLauncherOrHelperName(gp.ProcessName);
                        // Release tray-only or background helper processes with no window
                        if (stillOpen && (string.Equals(gp.ProcessName, "RobloxPlayerBeta", StringComparison.OrdinalIgnoreCase)
                            || !KnownGameProcesses.Contains(gp.ProcessName ?? "")))
                        {
                            stillOpen = gp.MainWindowHandle != IntPtr.Zero;
                        }
                        if (stillOpen)
                        {
                            IsGameProcessActive = true;
                            IsForegroundGame = true;
                            GameTitle = activeGameTitle;
                            return;
                        }
                    }
                }
                catch { }
                activeGamePid = 0;
                activeGameTitle = "ACTIVE GAME";
                IsGameProcessActive = false;
                lastGameProc = "";
            }

            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd != IntPtr.Zero)
                {
                    uint pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid != 0)
                    {
                        using (Process p = Process.GetProcessById((int)pid))
                        {
                            if (CheckIfGameProcess(p, hwnd)) return;
                        }
                    }
                }
            }
            catch { }

            DateTime now = DateTime.UtcNow;
            if ((now - lastGameScan).TotalSeconds >= 2.0)
            {
                lastGameScan = now;
                try
                {
                    foreach (Process p in Process.GetProcesses())
                    {
                        try
                        {
                            string pn = p.ProcessName ?? "";
                            if (KnownGameProcesses.Contains(pn) && p.MainWindowHandle != IntPtr.Zero)
                            {
                                string title = "";
                                try { title = p.MainWindowTitle ?? ""; } catch { }
                                SetGameInfo(pn, title);
                                activeGamePid = p.Id;
                                activeGameTitle = GameTitle;
                                IsGameProcessActive = true;
                                IsForegroundGame = true;
                                break;
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }
        }

        static bool IsExcludedGamePath(string lowPath)
        {
            if (string.IsNullOrEmpty(lowPath)) return false;
            if (lowPath.StartsWith(@"c:\windows\") || lowPath.Contains(@"\windows\systemapps\") ||
                lowPath.Contains(@"\windows\system32\") || lowPath.Contains(@"\windows\syswow64\") ||
                lowPath.Contains(@"\windows\immersivecontrolpanel\"))
                return true;
            if (lowPath.Contains(@"\windowsapps\") && !lowPath.Contains(@"\xboxgames\"))
                return true;
            if (lowPath.Contains("browser") || lowPath.Contains(@"\mozilla firefox\") ||
                lowPath.Contains(@"\google\chrome\") || lowPath.Contains(@"\bravesoftware\") ||
                lowPath.Contains(@"\microsoft\edge\") || lowPath.Contains(@"\opera\") ||
                lowPath.Contains(@"\vivaldi\"))
                return true;
            return false;
        }

        static bool IsLauncherOrHelperName(string procName)
        {
            if (string.IsNullOrEmpty(procName)) return true;
            string low = procName.ToLowerInvariant();
            return low.Contains("launcher") || low.Contains("updater") || low.Contains("crash") ||
                   low.Contains("anticheat") || low.Contains("battleye") || low.Contains("vanguard") ||
                   low.Contains("webview") || low.Contains("webhelper") || low.Contains("bootstrap") ||
                   low.Contains("install") || low.Contains("setup") || low.Contains("unins") ||
                   low.Contains("redist") || low.Contains("cefprocess") || low.Contains("helper") ||
                   low.Contains("patcher") || low.Contains("service") || low.Contains("daemon") ||
                   low.Contains("agent") || low.Contains("overlay") || low.Contains("sguard") ||
                   low.Contains("ace-") || low.Equals("kurogames");
        }

        bool CheckIfGameProcess(Process p, IntPtr hwnd)
        {
            string procName = p.ProcessName ?? "";
            if (NonGameProcesses.Contains(procName)) return false;

            string lowPath = "";
            try
            {
                string path = p.MainModule != null ? p.MainModule.FileName : "";
                if (!string.IsNullOrEmpty(path)) lowPath = path.ToLowerInvariant();
            }
            catch { }

            if (IsExcludedGamePath(lowPath)) return false;

            var sb = new StringBuilder(256);
            GetWindowText(hwnd, sb, sb.Capacity);
            string winTitle = sb.ToString().Trim();

            bool isKnownGame = KnownGameProcesses.Contains(procName);
            bool isGameFolder = false;
            if (!string.IsNullOrEmpty(lowPath) && !IsLauncherOrHelperName(procName))
            {
                if (lowPath.Contains(@"\steamapps\common\") ||
                    lowPath.Contains(@"\riot games\") ||
                    lowPath.Contains(@"\epic games\") ||
                    lowPath.Contains(@"\xboxgames\") ||
                    lowPath.Contains(@"\gog galaxy\games\") ||
                    lowPath.Contains(@"\ubisoft game launcher\games\") ||
                    lowPath.Contains(@"\ea games\") ||
                    lowPath.Contains(@"\origin games\") ||
                    lowPath.Contains(@"\battle.net\") ||
                    lowPath.Contains(@"\wuthering waves\") ||
                    lowPath.Contains(@"\kuro games\") ||
                    lowPath.Contains(@"\hoyoplay\games\") ||
                    lowPath.Contains(@"\roblox\versions\"))
                {
                    isGameFolder = true;
                }
            }

            bool isFullscreen3D = false;
            if (!isKnownGame && !isGameFolder && !IsLauncherOrHelperName(procName) && IsWindowVisible(hwnd))
            {
                const int GWL_STYLE = -16;
                const int WS_CAPTION = 0x00C00000;
                int style = GetWindowLong(hwnd, GWL_STYLE);
                bool hasTitleBar = (style & WS_CAPTION) == WS_CAPTION;
                RECT r;
                if (!hasTitleBar && GetWindowRect(hwnd, out r))
                {
                    int ww = r.Right - r.Left;
                    int wh = r.Bottom - r.Top;
                    var scr = Screen.PrimaryScreen.Bounds;
                    if (ww >= scr.Width && wh >= scr.Height && EffectiveGameGpuLoad >= 35f)
                        isFullscreen3D = true;
                }
            }

            if (isKnownGame || isGameFolder || isFullscreen3D)
            {
                IsForegroundGame = true;
                SetGameInfo(procName, winTitle);
                activeGamePid = p.Id;
                activeGameTitle = GameTitle;
                IsGameProcessActive = true;
                return true;
            }
            return false;
        }

        void SetGameInfo(string procName, string winTitle)
        {
            string trimmedWin = (winTitle ?? "").Trim();
            string cleanTitle = !string.IsNullOrEmpty(trimmedWin) ? trimmedWin : (procName ?? "");
            if (procName.Equals("RobloxPlayerBeta", StringComparison.OrdinalIgnoreCase) ||
                cleanTitle.Equals("RobloxPlayerBeta", StringComparison.OrdinalIgnoreCase))
            {
                cleanTitle = "ROBLOX";
            }
            else if (procName.Equals("Client-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ||
                     cleanTitle.Equals("Client-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ||
                     cleanTitle.IndexOf("Wuthering", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                cleanTitle = "WUTHERING WAVES";
            }
            else if (cleanTitle.IndexOf("VALORANT", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                cleanTitle = "VALORANT";
            }
            if (cleanTitle.Length > 24) cleanTitle = cleanTitle.Substring(0, 24).Trim();
            if (!string.IsNullOrEmpty(cleanTitle)) GameTitle = cleanTitle.ToUpperInvariant();

            if (procName != lastGameProc)
            {
                lastGameProc = procName;
                GameStartTime = DateTime.UtcNow;
            }
        }

        void CloseIoPdh()
        {
            if (pdhIoQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(pdhIoQuery); } catch { }
                pdhIoQuery = IntPtr.Zero;
                pdhNetRx = pdhNetTx = pdhDiskRead = pdhDiskWrite = IntPtr.Zero;
                pdhIoPrimed = false;
            }
        }

        double SumPdhArray(IntPtr counter)
        {
            if (counter == IntPtr.Zero) return 0.0;
            uint bufSize = 0, itemCount = 0;
            int st = PdhGetFormattedCounterArrayW(counter, 0x00000200u, ref bufSize, ref itemCount, IntPtr.Zero);
            if ((uint)st != 0x800007D2u || bufSize == 0 || itemCount == 0) return 0.0;
            IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                st = PdhGetFormattedCounterArrayW(counter, 0x00000200u, ref bufSize, ref itemCount, buf);
                if (st != 0) return 0.0;
                double sum = 0.0;
                int sz = Marshal.SizeOf(typeof(PDH_FMT_COUNTERVALUE_ITEM));
                for (uint i = 0; i < itemCount; i++)
                {
                    var item = (PDH_FMT_COUNTERVALUE_ITEM)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + i * sz), typeof(PDH_FMT_COUNTERVALUE_ITEM));
                    if (item.CStatus == 0 && item.doubleValue > 0.0) sum += item.doubleValue;
                }
                return sum;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        void UpdateIoMetrics()
        {
            if (!pdhIoPrimed || pdhIoQuery == IntPtr.Zero) return;
            try
            {
                if (PdhCollectQueryData(pdhIoQuery) != 0) return;
                NetDownKbps = (float)(SumPdhArray(pdhNetRx) / 1024.0);
                NetUpKbps = (float)(SumPdhArray(pdhNetTx) / 1024.0);

                uint type;
                PDH_FMT_COUNTERVALUE val;
                if (pdhDiskRead != IntPtr.Zero && PdhGetFormattedCounterValue(pdhDiskRead, 0x00000200u, out type, out val) == 0 && val.CStatus == 0)
                    DiskReadMbps = (float)Math.Max(0.0, val.doubleValue / (1024.0 * 1024.0));
                if (pdhDiskWrite != IntPtr.Zero && PdhGetFormattedCounterValue(pdhDiskWrite, 0x00000200u, out type, out val) == 0 && val.CStatus == 0)
                    DiskWriteMbps = (float)Math.Max(0.0, val.doubleValue / (1024.0 * 1024.0));
            }
            catch { }
        }

        float ReadRtssFps()
        {
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.ReadUInt32(0);
                    if (sig != 0x52545353u) return 0f; // "RTSS"
                    uint appEntrySize = acc.ReadUInt32(8);
                    uint appArrOffset = acc.ReadUInt32(12);
                    uint appArrSize = acc.ReadUInt32(16);
                    if (appEntrySize < 300 || appArrSize == 0 || appArrSize > 256) return 0f;

                    float bestFps = 0f;
                    int targetPid = activeGamePid;
                    for (uint i = 0; i < appArrSize; i++)
                    {
                        long off = appArrOffset + (long)i * appEntrySize;
                        uint pid = acc.ReadUInt32(off);
                        if (pid == 0) continue;
                        uint frameTimeUs = acc.ReadUInt32(off + 284);
                        if (frameTimeUs == 0) continue;
                        float fps = 1000000.0f / frameTimeUs;
                        if (fps < 1f || fps > 1500f) continue;
                        if (targetPid > 0 && pid == (uint)targetPid) return fps;
                        if (fps > bestFps) bestFps = fps;
                    }
                    return bestFps;
                }
            }
            catch { return 0f; }
        }

        static int ReadPowerInfoMaxMhz()
        {
            int count = Math.Max(1, Environment.ProcessorCount);
            IntPtr buf = Marshal.AllocHGlobal(count * 24);
            try
            {
                uint rc = CallNtPowerInformation(11, IntPtr.Zero, 0, buf, (uint)(count * 24));
                if (rc == 0)
                {
                    int maxMhz = Marshal.ReadInt32(buf, 4);
                    int curMhz = Marshal.ReadInt32(buf, 8);
                    return maxMhz > 0 ? maxMhz : curMhz;
                }
            }
            catch { }
            finally { Marshal.FreeHGlobal(buf); }
            return 0;
        }

        float ReadRealCpuGhz()
        {
            if (baseCpuMaxMhz <= 0) baseCpuMaxMhz = ReadPowerInfoMaxMhz();
            if (pdhCpuQuery != IntPtr.Zero && pdhCpuPrimed)
            {
                try
                {
                    if (PdhCollectQueryData(pdhCpuQuery) == 0)
                    {
                        uint type;
                        PDH_FMT_COUNTERVALUE val;
                        if (PdhGetFormattedCounterValue(pdhCpuPerfCounter, 0x00000200, out type, out val) == 0 &&
                            val.CStatus <= 1 && val.doubleValue > 5.0 && val.doubleValue <= 300.0 && baseCpuMaxMhz > 0)
                        {
                            double ghz = (baseCpuMaxMhz * (val.doubleValue / 100.0)) / 1000.0;
                            if (ghz >= 0.4 && ghz <= 6.5) return (float)ghz;
                        }
                    }
                }
                catch { }
            }
            return baseCpuMaxMhz > 0 ? (baseCpuMaxMhz / 1000f) : 3.5f;
        }

        void CloseCpuFreqPdh()
        {
            if (pdhCpuQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(pdhCpuQuery); } catch { }
                pdhCpuQuery = IntPtr.Zero;
                pdhCpuPerfCounter = IntPtr.Zero;
                pdhCpuPrimed = false;
            }
        }

        void ClosePdh()
        {
            if (pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(pdhQuery); } catch { }
                pdhQuery = IntPtr.Zero;
                pdhGpuCounter = IntPtr.Zero;
            }
        }

        void UpdateWallpaperGpuLoad()
        {
            if (GpuLoad < 12f)
            {
                WallpaperGpuLoad = 0f;
                return;
            }

            DateTime now = DateTime.UtcNow;
            if ((now - lastWallpaperPidScan).TotalSeconds >= 3.0)
            {
                lastWallpaperPidScan = now;
                wallpaperPids.Clear();
                var pidList = new List<int>();
                foreach (string name in WallpaperProcNames)
                {
                    try
                    {
                        foreach (Process p in Process.GetProcessesByName(name))
                        {
                            using (p)
                            {
                                if (wallpaperPids.Add(p.Id)) pidList.Add(p.Id);
                            }
                        }
                    }
                    catch { }
                }
                if (pidList.Count == 0)
                {
                    lastWallpaperPidSig = "";
                    WallpaperGpuLoad = 0f;
                    ClosePdh();
                    return;
                }
                pidList.Sort();
                string sig = string.Join(",", pidList);
                if (sig != lastWallpaperPidSig || pdhQuery == IntPtr.Zero)
                {
                    lastWallpaperPidSig = sig;
                    ClosePdh();
                    if (PdhOpenQuery(null, IntPtr.Zero, out pdhQuery) == 0 &&
                        PdhAddEnglishCounterW(pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out pdhGpuCounter) == 0)
                    {
                        PdhCollectQueryData(pdhQuery); // baseline sample
                    }
                    else
                    {
                        ClosePdh();
                    }
                    lastWallpaperSample = now;
                    return;
                }
            }

            if (pdhQuery == IntPtr.Zero || wallpaperPids.Count == 0)
            {
                WallpaperGpuLoad = 0f;
                return;
            }
            if ((now - lastWallpaperSample).TotalMilliseconds < 200) return;
            lastWallpaperSample = now;

            if (PdhCollectQueryData(pdhQuery) != 0) return;
            uint sz = 0, cnt = 0;
            int rc = PdhGetFormattedCounterArrayW(pdhGpuCounter, 0x00000200, ref sz, ref cnt, IntPtr.Zero);
            if (sz == 0 || (rc != 0 && unchecked((uint)rc) != 0x800007D2U)) return;

            IntPtr mem = Marshal.AllocHGlobal((int)sz);
            try
            {
                if (PdhGetFormattedCounterArrayW(pdhGpuCounter, 0x00000200, ref sz, ref cnt, mem) != 0) return;
                int stride = Marshal.SizeOf(typeof(PDH_FMT_COUNTERVALUE_ITEM));
                double sum = 0.0;
                for (uint i = 0; i < cnt; i++)
                {
                    var it = (PDH_FMT_COUNTERVALUE_ITEM)Marshal.PtrToStructure(IntPtr.Add(mem, (int)(i * stride)), typeof(PDH_FMT_COUNTERVALUE_ITEM));
                    if (it.CStatus > 1 || it.doubleValue <= 0.0) continue;
                    string inst = Marshal.PtrToStringUni(it.szName);
                    if (string.IsNullOrEmpty(inst) || !inst.StartsWith("pid_", StringComparison.Ordinal)) continue;
                    int u = inst.IndexOf('_', 4);
                    if (u <= 4) continue;
                    int pid;
                    if (!int.TryParse(inst.Substring(4, u - 4), out pid) || !wallpaperPids.Contains(pid)) continue;
                    if (inst.IndexOf("engtype_Copy", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    sum += it.doubleValue;
                }
                WallpaperGpuLoad = (float)Math.Min(GpuLoad, Math.Min(100.0, sum));
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        public void InjectDemoGaming()
        {
            IsForegroundGame = true;
            GameTitle = "STARFALL ODYSSEY";
            GameStartTime = DateTime.UtcNow.AddMinutes(-62);
            GpuLoad = 46f;
            GpuTemp = 58f;
            GpuHotspot = 64f;
            GpuPower = 142f;
            CpuLoad = 37f;
            CpuTemp = 61f;
            CpuPower = 48f;
            CpuGhz = 4.45f;
            GameFps = 144f;
            FpsHistory.Clear();
            for (int i = 0; i < 60; i++)
            {
                double t = i / 59.0;
                float f = (float)(135.0 + 14.0 * Math.Sin(t * Math.PI * 3.2) + 5.0 * Math.Cos(t * 9.0));
                FpsHistory.Add(f);
            }
        }

        bool IsPidExcludedForFps(int pid)
        {
            if (pid <= 4) return true;
            DateTime now = DateTime.UtcNow;
            if ((now - lastPidCacheClear).TotalSeconds >= 10.0)
            {
                lastPidCacheClear = now;
                pidNonGameCache.Clear();
            }
            bool cached;
            if (pidNonGameCache.TryGetValue(pid, out cached)) return cached;
            bool excluded = false;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string pn = p.ProcessName ?? "";
                    excluded = NonGameProcesses.Contains(pn) || pn.Equals("System", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { excluded = true; }
            pidNonGameCache[pid] = excluded;
            return excluded;
        }

        public void Dispose()
        {
            if (etwFps != null)
            {
                try { etwFps.Dispose(); } catch { }
                etwFps = null;
            }
            CloseCpuFreqPdh();
            CloseIoPdh();
            ClosePdh();
            if (pawnHandle != IntPtr.Zero)
            {
                try { pawnio_close(pawnHandle); } catch { }
                pawnHandle = IntPtr.Zero;
            }
            if (adlCtx != IntPtr.Zero)
            {
                try { ADL2_Main_Control_Destroy(adlCtx); } catch { }
                adlCtx = IntPtr.Zero;
            }
            if (nvmlInitialized)
            {
                try { nvmlShutdown(); } catch { }
                nvmlInitialized = false;
                nvmlDevice = IntPtr.Zero;
            }
        }
    }

    // =========================================================================
    // WINDOWS MEDIA SESSION READER (GSMTC: Title, Artist, Album, Timeline, Cover)
    // =========================================================================
    class MediaReader : IDisposable
    {
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public bool IsPlaying;
        public bool IsMusicSource;
        public TimeSpan Position = TimeSpan.Zero;
        public TimeSpan Duration = TimeSpan.Zero;
        public Bitmap CoverArt;
        public Bitmap BlurredBg;
        public string LastThumbError;
        public readonly object CoverLock = new object();
        public volatile bool MediaChangedWake;

        string lastTrackKey = "";
        string lastSourceApp = "";
        bool lastTrackClassifiedMusic = false;
        string lastConfirmedMusicBrowserApp = "";
        DateTime lastConfirmedMusicBrowserUtc = DateTime.MinValue;
        ulong loadedThumbHash = 0;
        bool hasLoadedThumb = false;
        int pendingThumbChecks = 0;
        DateTime nextThumbCheckUtc = DateTime.MinValue;
        volatile bool propsChangedSignal = false;
        GlobalSystemMediaTransportControlsSessionManager mgr;
        GlobalSystemMediaTransportControlsSession subscribedSession;

        static T WaitWinRT<T>(IAsyncOperation<T> op, int timeoutMs = 600)
        {
            int waited = 0;
            while (op.Status == AsyncStatus.Started && waited < timeoutMs)
            {
                Thread.Sleep(10);
                waited += 10;
            }
            return op.Status == AsyncStatus.Completed ? op.GetResults() : default(T);
        }

        static T WaitWinRTProg<T, P>(IAsyncOperationWithProgress<T, P> op, int timeoutMs = 600)
        {
            int waited = 0;
            while (op.Status == AsyncStatus.Started && waited < timeoutMs)
            {
                Thread.Sleep(10);
                waited += 10;
            }
            return op.Status == AsyncStatus.Completed ? op.GetResults() : default(T);
        }

        void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            propsChangedSignal = true;
        }

        void EnsureSessionSubscription(GlobalSystemMediaTransportControlsSession session)
        {
            if (object.ReferenceEquals(session, subscribedSession)) return;
            if (subscribedSession != null)
            {
                try { subscribedSession.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
                subscribedSession = null;
            }
            if (session != null)
            {
                try
                {
                    session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    subscribedSession = session;
                }
                catch { }
            }
        }

        static bool IsHexBrowserAppId(string app)
        {
            if (string.IsNullOrEmpty(app) || app.Length != 16) return false;
            for (int i = 0; i < 16; i++)
            {
                char c = app[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        static bool HasOpenBrowserWindowTitle(string keyword)
        {
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string pn = (p.ProcessName ?? "").ToLowerInvariant();
                        if (pn == "brave" || pn == "chrome" || pn == "msedge" || pn == "firefox" || pn == "opera" || pn == "vivaldi" || pn == "zen")
                        {
                            string wt = p.MainWindowTitle ?? "";
                            if (wt.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return false;
        }

        static bool ClassifyIsMusicSource(string appId, string title, string artist, string album, Windows.Media.MediaPlaybackType? playbackType, TimeSpan duration, bool recentMusicBrowser)
        {
            string app = (appId ?? "").ToLowerInvariant();
            string t = (title ?? "").ToLowerInvariant();
            string a = (artist ?? "").ToLowerInvariant();
            string al = (album ?? "").ToLowerInvariant();
            string combined = t + " " + a + " " + al;

            // 1. Dedicated music player apps => always music
            string[] musicApps = {
                "spotify", "applemusic", "musicbee", "foobar2000", "tidal", "ytmdesktop",
                "youtubemusic", "youtube music", "aimp", "itunes", "deezer", "qobuz",
                "soundcloud", "amazonmusic", "cider", "pear-desktop", "th-ch", "zunemusic", "nullbeat"
            };
            for (int i = 0; i < musicApps.Length; i++)
                if (app.Contains(musicApps[i])) return true;

            // 2. Hard-reject social / short-form / video streaming keywords
            string[] nonMusicKeywords = {
                "tiktok", "#fyp", "#foryou", "#shorts", "reels", "instagram", "facebook",
                "twitch", "netflix", "disney+", "crunchyroll", "prime video", "bilibili",
                "reddit", "x.com", "twitter"
            };
            for (int i = 0; i < nonMusicKeywords.Length; i++)
                if (combined.Contains(nonMusicKeywords[i])) return false;

            // 3. Dedicated video players => only music if explicitly flagged as Music
            string[] videoApps = { "vlc", "mpv", "mpc-hc", "mpc-be", "potplayer", "video.ui", "stremio", "netflix", "plex", "jellyfin" };
            for (int i = 0; i < videoApps.Length; i++)
                if (app.Contains(videoApps[i]))
                    return playbackType.HasValue && playbackType.Value == Windows.Media.MediaPlaybackType.Music;

            // 4. Web browsers (Chrome / Edge / Brave / Firefox / Opera / Vivaldi / Zen + 16-char Gecko hex AppIds)
            bool isBrowser = app.Contains("chrome") || app.Contains("msedge") || app.Contains("edge") ||
                             app.Contains("brave") || app.Contains("firefox") || app.Contains("opera") ||
                             app.Contains("vivaldi") || app.Contains("arc") || app.Contains("zen") ||
                             IsHexBrowserAppId(app);
            if (isBrowser)
            {
                // YouTube Music, Spotify Web, Apple Music Web, SoundCloud, Bandcamp populate AlbumTitle
                if (!string.IsNullOrWhiteSpace(album)) return true;

                // Reject non-YouTube social/video sites even if SMTC title doesn't mention the site name
                if (HasOpenBrowserWindowTitle("TikTok") ||
                    HasOpenBrowserWindowTitle("Facebook") ||
                    HasOpenBrowserWindowTitle("Instagram") ||
                    HasOpenBrowserWindowTitle("Twitch") ||
                    HasOpenBrowserWindowTitle("Netflix") ||
                    HasOpenBrowserWindowTitle("Crunchyroll") ||
                    HasOpenBrowserWindowTitle("Reddit") ||
                    HasOpenBrowserWindowTitle("Bilibili") ||
                    HasOpenBrowserWindowTitle(" / X"))
                    return false;

                // YouTube & YouTube Music exception: allow any YouTube video/music into Music Mode
                if (HasOpenBrowserWindowTitle("YouTube"))
                    return true;

                // Background YouTube / YouTube Music continuation (when switched to another tab):
                // YouTube always sets Artist to the channel name; keep it in Music Mode
                if (recentMusicBrowser || !string.IsNullOrWhiteSpace(artist))
                    return true;

                return false;
            }

            // 5. Any other app: allow only if it provides Album metadata (don't trust bare PlaybackType.Music from unknown apps)
            if (!string.IsNullOrWhiteSpace(album)) return true;
            return false;
        }

        public void Update()
        {
            try
            {
                if (mgr == null)
                    mgr = WaitWinRT(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                if (mgr == null) return;

                var session = mgr.GetCurrentSession();
                EnsureSessionSubscription(session);
                if (session == null)
                {
                    IsPlaying = false;
                    IsMusicSource = false;
                    return;
                }

                var info = session.GetPlaybackInfo();
                IsPlaying = info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                var timeline = session.GetTimelineProperties();
                if (timeline != null)
                {
                    Duration = timeline.EndTime > TimeSpan.Zero ? timeline.EndTime : TimeSpan.Zero;
                    TimeSpan pos = timeline.Position;
                    if (IsPlaying && timeline.LastUpdatedTime != DateTimeOffset.MinValue)
                    {
                        TimeSpan elapsed = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
                        if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(10))
                            pos += elapsed;
                    }
                    if (Duration > TimeSpan.Zero && pos > Duration) pos = Duration;
                    if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
                    Position = pos;
                }

                var props = WaitWinRT(session.TryGetMediaPropertiesAsync());
                if (props != null)
                {
                    Title = props.Title ?? "";
                    Artist = props.Artist ?? "";
                    Album = props.AlbumTitle ?? "";
                    string appId = "";
                    try { appId = session.SourceAppUserModelId ?? ""; } catch { }
                    Windows.Media.MediaPlaybackType? pbType = null;
                    try { if (info != null) pbType = info.PlaybackType; } catch { }

                    if (string.IsNullOrEmpty(Title))
                    {
                        IsMusicSource = false;
                        if (!string.IsNullOrEmpty(lastTrackKey))
                        {
                            lastTrackKey = "";
                            lastTrackClassifiedMusic = false;
                            ClearCover();
                        }
                        return;
                    }

                    string key = Title + "|" + Artist + "|" + Album + "|" + appId;
                    if (key != lastTrackKey || appId != lastSourceApp)
                    {
                        bool recentMusicBrowser = !string.IsNullOrEmpty(appId) &&
                            string.Equals(appId, lastConfirmedMusicBrowserApp, StringComparison.OrdinalIgnoreCase) &&
                            (DateTime.UtcNow - lastConfirmedMusicBrowserUtc).TotalMinutes <= 30.0;
                        bool isMus = ClassifyIsMusicSource(appId, Title, Artist, Album, pbType, Duration, recentMusicBrowser);
                        lastTrackClassifiedMusic = isMus;
                        if (isMus && !string.IsNullOrEmpty(appId))
                        {
                            lastConfirmedMusicBrowserApp = appId;
                            lastConfirmedMusicBrowserUtc = DateTime.UtcNow;
                        }
                        lastTrackKey = key;
                        lastSourceApp = appId;
                        pendingThumbChecks = 10; // re-check over ~5s in case player updates art after title
                        nextThumbCheckUtc = DateTime.UtcNow;
                        propsChangedSignal = false;
                        MediaChangedWake = true;
                    }
                    else
                    {
                        // Keep sticky true if already confirmed music (e.g. user switched browser tabs!),
                        // or re-check if previously false and user switched back to YouTube Music tab
                        if (!lastTrackClassifiedMusic && ClassifyIsMusicSource(appId, Title, Artist, Album, pbType, Duration, false))
                        {
                            lastTrackClassifiedMusic = true;
                            if (!string.IsNullOrEmpty(appId))
                            {
                                lastConfirmedMusicBrowserApp = appId;
                                lastConfirmedMusicBrowserUtc = DateTime.UtcNow;
                            }
                        }
                        if (propsChangedSignal)
                        {
                            propsChangedSignal = false;
                            if (pendingThumbChecks < 4) pendingThumbChecks = 4;
                            nextThumbCheckUtc = DateTime.UtcNow;
                        }
                    }
                    IsMusicSource = lastTrackClassifiedMusic;

                    if (pendingThumbChecks > 0 && DateTime.UtcNow >= nextThumbCheckUtc)
                    {
                        pendingThumbChecks--;
                        nextThumbCheckUtc = DateTime.UtcNow.AddMilliseconds(500);
                        RefreshThumbnailIfChanged(props.Thumbnail);
                    }
                }
            }
            catch
            {
                EnsureSessionSubscription(null);
                mgr = null;
            }
        }

        void ClearCover()
        {
            lock (CoverLock)
            {
                if (CoverArt != null) { CoverArt.Dispose(); CoverArt = null; }
                if (BlurredBg != null) { BlurredBg.Dispose(); BlurredBg = null; }
                loadedThumbHash = 0;
                hasLoadedThumb = false;
            }
        }

        static ulong ComputeFnv1a64(byte[] data)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
            {
                h ^= data[i];
                h *= 1099511628211UL;
            }
            return h;
        }

        void RefreshThumbnailIfChanged(IRandomAccessStreamReference thumbRef)
        {
            if (thumbRef == null)
            {
                ClearCover();
                LastThumbError = "thumbRef is null";
                return;
            }

            try
            {
                using (var stream = WaitWinRT(thumbRef.OpenReadAsync(), 1500))
                {
                    if (stream == null || stream.Size == 0)
                    {
                        ClearCover();
                        LastThumbError = "stream null or 0";
                        return;
                    }
                    uint sz = (uint)stream.Size;
                    var buf = new Windows.Storage.Streams.Buffer(sz);
                    var readBuf = WaitWinRTProg(stream.ReadAsync(buf, sz, InputStreamOptions.None), 1500);
                    if (readBuf == null) readBuf = buf;
                    using (var dr = DataReader.FromBuffer(readBuf))
                    {
                        byte[] bytes = new byte[readBuf.Length];
                        dr.ReadBytes(bytes);
                        if (bytes.Length == 0)
                        {
                            ClearCover();
                            return;
                        }
                        ulong hash = ComputeFnv1a64(bytes);
                        if (hasLoadedThumb && hash == loadedThumbHash) return;

                        using (var ms = new MemoryStream(bytes))
                        using (var raw = new Bitmap(ms))
                        {
                            var newCover = CreateCroppedSquareCover(raw, 480);
                            var newBg = CreateBlurredCyanBackdrop(raw, 480, 480);
                            lock (CoverLock)
                            {
                                if (CoverArt != null) CoverArt.Dispose();
                                if (BlurredBg != null) BlurredBg.Dispose();
                                CoverArt = newCover;
                                BlurredBg = newBg;
                                loadedThumbHash = hash;
                                hasLoadedThumb = true;
                            }
                            MediaChangedWake = true;
                            LastThumbError = "OK (" + raw.Width + "x" + raw.Height + ")";
                        }
                    }
                }
            }
            catch (Exception ex) { LastThumbError = ex.Message; }
        }

        static Bitmap CreateCroppedSquareCover(Bitmap src, int size)
        {
            int w = src.Width, h = src.Height;
            int top = 0, bottom = h - 1, left = 0, right = w - 1;
            int maxTrimY = (int)(h * 0.28);
            int maxTrimX = (int)(w * 0.28);

            // Auto-trim baked-in black letterbox/pillarbox bars (e.g. YouTube 4:3/16:9 thumbnails)
            try
            {
                while (top < maxTrimY && IsDarkRow(src, top, left, right)) top++;
                while (bottom > h - 1 - maxTrimY && IsDarkRow(src, bottom, left, right)) bottom--;
                while (left < maxTrimX && IsDarkCol(src, left, top, bottom)) left++;
                while (right > w - 1 - maxTrimX && IsDarkCol(src, right, top, bottom)) right--;
            }
            catch { top = 0; bottom = h - 1; left = 0; right = w - 1; }

            int cw = Math.Max(1, right - left + 1);
            int ch = Math.Max(1, bottom - top + 1);
            if (cw < w / 3 || ch < h / 3) { left = 0; top = 0; cw = w; ch = h; }

            // True 1:1 center-crop (never stretches or squeezes)
            int side = Math.Min(cw, ch);
            int sx = left + (cw - side) / 2;
            int sy = top + (ch - side) / 2;

            var dst = new Bitmap(size, size, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, size, size), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
            }
            return dst;
        }

        static bool IsDarkRow(Bitmap bmp, int y, int x0, int x1)
        {
            int step = Math.Max(1, (x1 - x0) / 16);
            int sum = 0, cnt = 0;
            for (int x = x0; x <= x1; x += step)
            {
                Color c = bmp.GetPixel(x, y);
                sum += (c.R + c.G + c.B) / 3;
                cnt++;
            }
            return cnt > 0 && (sum / cnt) < 12;
        }

        static bool IsDarkCol(Bitmap bmp, int x, int y0, int y1)
        {
            int step = Math.Max(1, (y1 - y0) / 16);
            int sum = 0, cnt = 0;
            for (int y = y0; y <= y1; y += step)
            {
                Color c = bmp.GetPixel(x, y);
                sum += (c.R + c.G + c.B) / 3;
                cnt++;
            }
            return cnt > 0 && (sum / cnt) < 12;
        }

        static Bitmap CreateBlurredCyanBackdrop(Bitmap src, int w, int h)
        {
            using (var tiny = new Bitmap(24, 24))
            {
                using (var g = Graphics.FromImage(tiny))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(src, new Rectangle(0, 0, 24, 24));
                }
                var bg = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(bg))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(tiny, new Rectangle(0, 0, w, h));
                    using (var dark = new SolidBrush(Color.FromArgb(238, 2, 10, 14)))
                        g.FillRectangle(dark, 0, 0, w, h);
                }
                return bg;
            }
        }

        public void Dispose()
        {
            EnsureSessionSubscription(null);
            ClearCover();
        }
    }

    // =========================================================================
    // WASAPI LOOPBACK AUDIO CAPTURE + CAVA SPECTRUM VISUALIZER
    // =========================================================================
    class WasapiCava : IDisposable
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumeratorComObject { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioClient
        {
            int Initialize(int ShareMode, int StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
            int GetBufferSize(out uint pNumBufferFrames);
            int GetStreamLatency(out long phnsLatency);
            int GetCurrentPadding(out uint pNumPaddingFrames);
            int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            int GetMixFormat(out IntPtr ppDeviceFormat);
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr eventHandle);
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioCaptureClient
        {
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            int ReleaseBuffer(uint NumFramesRead);
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        public readonly int NumBars;
        public readonly float[] Bars;
        public readonly float[] Peaks;
        readonly float[] fallVelocity;
        readonly float[] ringBuffer = new float[2048];
        readonly double[] fftRe = new double[1024];
        readonly double[] fftIm = new double[1024];
        readonly float[] rawTarget;
        readonly float[] smoothed;
        readonly int[] bin0Cache;
        readonly int[] bin1Cache;
        readonly double[] eqCache;
        float[] sampleScratch = new float[2048];
        int cachedBinSampleRate = -1;
        static readonly double[] HannWindow = CreateHannWindow(1024);

        static double[] CreateHannWindow(int n)
        {
            double[] w = new double[n];
            for (int i = 0; i < n; i++)
                w[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
            return w;
        }
        int ringPos;
        float smoothMax = 0.15f;
        long lastSpectrumTicks;
        public float PeakLevel { get; private set; }

        IAudioClient client;
        IAudioCaptureClient capture;
        int channels = 2;
        int sampleRate = 48000;

        public WasapiCava(int numBars)
        {
            NumBars = numBars;
            Bars = new float[numBars];
            Peaks = new float[numBars];
            fallVelocity = new float[numBars];
            rawTarget = new float[numBars];
            smoothed = new float[numBars];
            bin0Cache = new int[numBars];
            bin1Cache = new int[numBars];
            eqCache = new double[numBars];
            InitWasapi();
        }

        void EnsureBinCache()
        {
            if (cachedBinSampleRate == sampleRate) return;
            cachedBinSampleRate = sampleRate;
            const int N = 1024;
            const double fMin = 42.0;
            const double fMax = 14000.0;
            for (int b = 0; b < NumBars; b++)
            {
                double t0 = (double)b / NumBars;
                double t1 = (double)(b + 1) / NumBars;
                double freq0 = fMin * Math.Pow(fMax / fMin, t0);
                double freq1 = fMin * Math.Pow(fMax / fMin, t1);
                int b0 = Math.Max(1, (int)Math.Floor(freq0 * N / sampleRate));
                int b1 = Math.Min(N / 2 - 1, Math.Max(b0, (int)Math.Ceiling(freq1 * N / sampleRate)));
                bin0Cache[b] = b0;
                bin1Cache[b] = b1;
                eqCache[b] = Math.Pow(freq0 / 100.0, 0.32) * (b < 8 ? 1.25 : 1.0);
            }
        }

        void InitWasapi()
        {
            IntPtr fmtPtr = IntPtr.Zero;
            try
            {
                var enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
                IMMDevice device;
                enumerator.GetDefaultAudioEndpoint(0, 0, out device);
                Guid iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                object obj;
                device.Activate(ref iidAudioClient, 23, IntPtr.Zero, out obj);
                client = (IAudioClient)obj;
                client.GetMixFormat(out fmtPtr);
                channels = Marshal.ReadInt16(fmtPtr, 2);
                sampleRate = Marshal.ReadInt32(fmtPtr, 4);
                client.Initialize(0, 0x00020000, 1000000, 0, fmtPtr, IntPtr.Zero);
                Guid iidCapture = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                object capObj;
                client.GetService(ref iidCapture, out capObj);
                capture = (IAudioCaptureClient)capObj;
                client.Start();
            }
            catch
            {
                client = null;
                capture = null;
            }
            finally
            {
                if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
            }
        }

        public void Update()
        {
            if (capture == null)
            {
                InitWasapi();
                if (capture == null) return;
            }

            float maxAmp = 0f;
            bool gotAudio = false;
            try
            {
                uint packetSize;
                capture.GetNextPacketSize(out packetSize);
                while (packetSize > 0)
                {
                    IntPtr dataPtr;
                    uint numFrames, flags;
                    ulong devPos, qpcPos;
                    capture.GetBuffer(out dataPtr, out numFrames, out flags, out devPos, out qpcPos);
                    if ((flags & 2) == 0 && numFrames > 0)
                    {
                        gotAudio = true;
                        int count = (int)numFrames * channels;
                        if (sampleScratch.Length < count) sampleScratch = new float[count];
                        Marshal.Copy(dataPtr, sampleScratch, 0, count);
                        for (int i = 0; i < (int)numFrames; i++)
                        {
                            float mono = sampleScratch[i * channels];
                            if (channels > 1) mono = 0.5f * (mono + sampleScratch[i * channels + 1]);
                            float a = Math.Abs(mono);
                            if (a > maxAmp) maxAmp = a;
                            ringBuffer[ringPos] = mono;
                            ringPos = (ringPos + 1) & 2047;
                        }
                    }
                    else if (numFrames > 0)
                    {
                        gotAudio = true;
                        for (int i = 0; i < (int)numFrames; i++)
                        {
                            ringBuffer[ringPos] = 0f;
                            ringPos = (ringPos + 1) & 2047;
                        }
                    }
                    capture.ReleaseBuffer(numFrames);
                    capture.GetNextPacketSize(out packetSize);
                }
            }
            catch
            {
                capture = null;
                return;
            }

            if (gotAudio) PeakLevel = maxAmp * 0.6f + PeakLevel * 0.4f;
            else PeakLevel *= 0.94f;
            ComputeCavaSpectrum();
        }

        void ComputeCavaSpectrum()
        {
            const int N = 1024;
            EnsureBinCache();
            for (int i = 0; i < N; i++)
            {
                float s = ringBuffer[(ringPos - N + i) & 2047];
                fftRe[i] = s * HannWindow[i];
                fftIm[i] = 0.0;
            }

            Fft(fftRe, fftIm, N);

            float framePeak = 0.01f;
            for (int b = 0; b < NumBars; b++)
            {
                int bin0 = bin0Cache[b];
                int bin1 = bin1Cache[b];

                double sum = 0;
                for (int k = bin0; k <= bin1; k++)
                {
                    double mag = Math.Sqrt(fftRe[k] * fftRe[k] + fftIm[k] * fftIm[k]);
                    if (mag > sum) sum = mag;
                }

                float val = (float)(sum * eqCache[b]);
                rawTarget[b] = val;
                if (val > framePeak) framePeak = val;
            }

            for (int b = 0; b < NumBars; b++)
            {
                float v = rawTarget[b] * 0.65f;
                if (b > 0) v += rawTarget[b - 1] * 0.175f;
                if (b + 1 < NumBars) v += rawTarget[b + 1] * 0.175f;
                smoothed[b] = v;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            float dt = 0.016f;
            if (lastSpectrumTicks != 0)
                dt = (float)Math.Max(0.004, Math.Min(0.08, (nowTicks - lastSpectrumTicks) / (double)Stopwatch.Frequency));
            lastSpectrumTicks = nowTicks;
            float riseAlpha = 1.0f - (float)Math.Exp(-dt * 28.0);

            if (framePeak > smoothMax) smoothMax = smoothMax * 0.72f + framePeak * 0.28f;
            else smoothMax = Math.Max(0.08f, smoothMax * (1.0f - dt * 0.85f) + framePeak * (dt * 0.85f));

            for (int b = 0; b < NumBars; b++)
            {
                float norm = Math.Min(1.0f, smoothed[b] / (smoothMax * 0.92f));
                if (PeakLevel < 0.002f) norm = 0f;

                if (norm >= Bars[b])
                {
                    Bars[b] += (norm - Bars[b]) * riseAlpha;
                    fallVelocity[b] = 0.35f;
                }
                else
                {
                    Bars[b] = Math.Max(norm, Bars[b] - fallVelocity[b] * dt);
                    fallVelocity[b] = Math.Min(2.6f, fallVelocity[b] + 3.2f * dt);
                }

                if (Bars[b] >= Peaks[b]) Peaks[b] = Bars[b];
                else Peaks[b] = Math.Max(Bars[b], Peaks[b] - 0.55f * dt);
            }
        }

        public void InjectDemoSpectrum()
        {
            for (int i = 0; i < NumBars; i++)
            {
                double x = (double)i / NumBars;
                double wave = Math.Exp(-x * 1.45) * (0.62 + 0.38 * Math.Sin(x * 19.0));
                Bars[i] = (float)Math.Max(0.06, Math.Min(0.98, wave));
                Peaks[i] = Math.Min(1.0f, Bars[i] + 0.05f);
            }
        }

        static void Fft(double[] re, double[] im, int n)
        {
            int j = 0;
            for (int i = 0; i < n; i++)
            {
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
                int m = n >> 1;
                while (m >= 1 && j >= m) { j -= m; m >>= 1; }
                j += m;
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wlenRe = Math.Cos(ang), wlenIm = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double wRe = 1.0, wIm = 0.0;
                    int half = len >> 1;
                    for (int k = 0; k < half; k++)
                    {
                        int u = i + k, v = i + k + half;
                        double tRe = re[v] * wRe - im[v] * wIm;
                        double tIm = re[v] * wIm + im[v] * wRe;
                        re[v] = re[u] - tRe; im[v] = im[u] - tIm;
                        re[u] += tRe; im[u] += tIm;
                        double nextWRe = wRe * wlenRe - wIm * wlenIm;
                        wIm = wRe * wlenIm + wIm * wlenRe;
                        wRe = nextWRe;
                    }
                }
            }
        }

        public void Dispose()
        {
            if (client != null)
            {
                try { client.Stop(); } catch { }
                client = null;
            }
        }
    }

    // =========================================================================
    // ANIMATED CYAN MATRIX RAIN + SMOOTH TYPOGRAPHY RENDERER FOR 480x480 PANEL
    // =========================================================================
    sealed class MatrixRain
    {
        sealed class Drop
        {
            public int X;
            public float HeadY;
            public float Speed;
            public int TrailLen;
            public float Intensity;
            public string[] Chars;
        }

        const string Charset = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ#$%*+=<>";
        static readonly string[] CharStrings = CreateCharStrings();
        static string[] CreateCharStrings()
        {
            string[] arr = new string[Charset.Length];
            for (int i = 0; i < Charset.Length; i++) arr[i] = Charset[i].ToString();
            return arr;
        }
        readonly int width;
        readonly int height;
        readonly int cellStep;
        readonly Drop[] drops;
        readonly Random rng = new Random(2026);
        readonly object sync = new object();
        long lastTicks;
        double shimmerAccum;

        public MatrixRain(int w, int h, int colSpacing)
        {
            width = w;
            height = h;
            cellStep = 21;
            int cols = Math.Max(1, (w - 24) / colSpacing);
            drops = new Drop[cols];

            for (int c = 0; c < cols; c++)
            {
                int trail = rng.Next(7, 14);
                string[] chars = new string[trail + 1];
                for (int k = 0; k < chars.Length; k++)
                    chars[k] = CharStrings[rng.Next(CharStrings.Length)];

                // Spread streams evenly across the full height so frame 0 / previews look rich
                float startY = (float)((c * 67 + rng.Next(0, 120)) % (h + 150)) + 40f;
                drops[c] = new Drop
                {
                    X = 12 + c * colSpacing + (rng.Next(3) - 1),
                    HeadY = startY,
                    Speed = 95f + (float)rng.NextDouble() * 110f,
                    TrailLen = trail,
                    Intensity = 0.68f + (float)rng.NextDouble() * 0.32f,
                    Chars = chars
                };
            }
        }

        public void Render(Graphics g, Color primary, Color iceWhite, float brightnessScale)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            Font glyphFont = Renderer.GetFont("Cascadia Mono", 20f, FontStyle.Bold);

            lock (sync)
            {
                float dt = 0f;
                if (lastTicks != 0)
                {
                    double sec = (nowTicks - lastTicks) / (double)Stopwatch.Frequency;
                    dt = (float)Math.Max(0.0, Math.Min(0.12, sec));
                }
                lastTicks = nowTicks;

                if (dt > 0f)
                {
                    shimmerAccum += dt;
                    bool doShimmer = shimmerAccum >= 0.085;
                    if (doShimmer) shimmerAccum = 0.0;

                    for (int i = 0; i < drops.Length; i++)
                    {
                        Drop d = drops[i];
                        d.HeadY += d.Speed * dt;
                        float tailBottom = d.HeadY - (d.TrailLen + 1) * cellStep;
                        if (tailBottom > height + 16)
                        {
                            d.HeadY = -(float)rng.Next(10, 110);
                            d.Speed = 95f + (float)rng.NextDouble() * 110f;
                            d.Intensity = 0.68f + (float)rng.NextDouble() * 0.32f;
                        }
                        if (doShimmer && rng.NextDouble() < 0.45)
                        {
                            d.Chars[0] = CharStrings[rng.Next(CharStrings.Length)];
                            d.Chars[rng.Next(d.Chars.Length)] = CharStrings[rng.Next(CharStrings.Length)];
                        }
                    }
                }

                GraphicsState mState = g.Save();
                g.SetClip(new Rectangle(8, 8, width - 16, height - 16));
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var br = new SolidBrush(primary))
                {
                    for (int i = 0; i < drops.Length; i++)
                    {
                        Drop d = drops[i];
                        int maxK = d.TrailLen;
                        for (int k = 0; k <= maxK; k++)
                        {
                            float cy = d.HeadY - k * cellStep;
                            if (cy < -cellStep || cy > height + 4) continue;

                            float norm = 1.0f - (k / (float)(maxK + 1));
                            float fade = norm * (0.85f + 0.15f * norm) * d.Intensity * brightnessScale;
                            int alpha = Math.Max(0, Math.Min(255, (int)(245f * fade)));
                            if (alpha < 12) continue;

                            if (k == 0)
                            {
                                br.Color = Color.FromArgb(Math.Max(0, Math.Min(255, (int)(110f * d.Intensity * brightnessScale))), primary);
                                g.DrawString(d.Chars[0], glyphFont, br, d.X + 1.2f, cy + 1.2f, Renderer.TypoFormat);
                                br.Color = Color.FromArgb(Math.Max(0, Math.Min(255, (int)(248f * d.Intensity * brightnessScale))), iceWhite);
                                g.DrawString(d.Chars[0], glyphFont, br, d.X, cy, Renderer.TypoFormat);
                            }
                            else
                            {
                                int r = (int)(primary.R * 0.45f);
                                int gr = (int)(primary.G * (0.72f + 0.28f * norm));
                                int b = (int)(primary.B * (0.78f + 0.22f * norm));
                                br.Color = Color.FromArgb(alpha, r, gr, b);
                                g.DrawString(d.Chars[k % d.Chars.Length], glyphFont, br, d.X, cy, Renderer.TypoFormat);
                            }
                        }
                    }
                }
                g.Restore(mState);
            }
        }
    }

    // =========================================================================
    // LIVE WALLPAPER ENGINE (BUILT-IN ANIMATIONS + CUSTOM GIF / MP4 / IMAGES)
    // =========================================================================
    static class LiveWallpaperEngine
    {
        sealed class SlotState
        {
            public readonly object Sync = new object();
            public string LoadedSpec = "";
            public string LoadedPath = "";
            public DateTime LoadedWriteUtc = DateTime.MinValue;
            public readonly List<Bitmap> GifFrames = new List<Bitmap>();
            public readonly List<int> GifDelaysMs = new List<int>();
            public int GifTotalMs;
            public Bitmap CachedWideStatic;
            public Bitmap CachedSquareStatic;
            public MfVideoDecoder VideoDecoder;
            public float SmoothedLuma = 0.05f;
            public long LastLumaSampleMs = -1000;
            public bool LastBrightState;

            public void ClearLocked()
            {
                if (VideoDecoder != null)
                {
                    try { VideoDecoder.Dispose(); } catch { }
                    VideoDecoder = null;
                }
                if (CachedWideStatic != null) { try { CachedWideStatic.Dispose(); } catch { } CachedWideStatic = null; }
                if (CachedSquareStatic != null) { try { CachedSquareStatic.Dispose(); } catch { } CachedSquareStatic = null; }
                foreach (var b in GifFrames)
                {
                    try { b.Dispose(); } catch { }
                }
                GifFrames.Clear();
                GifDelaysMs.Clear();
                GifTotalMs = 0;
            }
        }

        static readonly SlotState[] Slots = { new SlotState(), new SlotState(), new SlotState() };
        static readonly Stopwatch Clock = Stopwatch.StartNew();

        static int GetSlotIndex(Config cfg, bool isWide, bool isMusicMode)
        {
            if (isMusicMode && cfg != null && !string.IsNullOrWhiteSpace(cfg.MusicWallpaper) &&
                !cfg.MusicWallpaper.Equals("same", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (cfg == null || !cfg.IsSplitMode) return 0;
            if (isWide) return 0;
            if (string.Equals(cfg.TrofeoWallpaper, cfg.LovingWallpaper, StringComparison.OrdinalIgnoreCase)) return 0;
            return 1;
        }

        public static bool IsBrightBackgroundFor(Config cfg, bool isWide, bool isMusicMode = false)
        {
            return Slots[GetSlotIndex(cfg, isWide, isMusicMode)].LastBrightState;
        }

        static void UpdateLuminanceFromBitmap(SlotState slot, Bitmap src, int sx, int sy, int sw, int sh, float alpha)
        {
            long nowMs = Clock.ElapsedMilliseconds;
            if (nowMs - slot.LastLumaSampleMs < 180) return;
            slot.LastLumaSampleMs = nowMs;
            if (src == null || sw <= 0 || sh <= 0) return;

            try
            {
                PixelFormat pf = src.PixelFormat;
                int bpp = (pf == PixelFormat.Format32bppArgb || pf == PixelFormat.Format32bppRgb || pf == PixelFormat.Format32bppPArgb) ? 4
                        : (pf == PixelFormat.Format24bppRgb ? 3 : 0);
                if (bpp == 0) return;

                var bd = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, pf);
                try
                {
                    double sum = 0.0;
                    int cnt = 0;
                    const int cols = 10, rows = 6;
                    for (int r = 0; r < rows; r++)
                    {
                        int py = Math.Max(0, Math.Min(src.Height - 1, sy + (int)((r + 0.5) * sh / rows)));
                        IntPtr rowPtr = IntPtr.Add(bd.Scan0, py * bd.Stride);
                        for (int c = 0; c < cols; c++)
                        {
                            int px = Math.Max(0, Math.Min(src.Width - 1, sx + (int)((c + 0.5) * sw / cols)));
                            int off = px * bpp;
                            byte b = Marshal.ReadByte(rowPtr, off + 0);
                            byte g = Marshal.ReadByte(rowPtr, off + 1);
                            byte red = Marshal.ReadByte(rowPtr, off + 2);
                            sum += (0.299 * red + 0.587 * g + 0.114 * b) / 255.0;
                            cnt++;
                        }
                    }
                    if (cnt > 0)
                    {
                        float effLuma = (float)(sum / cnt) * alpha;
                        slot.SmoothedLuma = slot.SmoothedLuma * 0.72f + effLuma * 0.28f;
                        if (!slot.LastBrightState && slot.SmoothedLuma >= 0.45f) slot.LastBrightState = true;
                        else if (slot.LastBrightState && slot.SmoothedLuma <= 0.37f) slot.LastBrightState = false;
                    }
                }
                finally { src.UnlockBits(bd); }
            }
            catch { }
        }

        struct Star { public float X, Y, Z; }
        static readonly Star[] Stars = InitStars(130);

        static Star[] InitStars(int count)
        {
            var rng = new Random(7331);
            var arr = new Star[count];
            for (int i = 0; i < count; i++)
            {
                arr[i] = new Star
                {
                    X = (float)(rng.NextDouble() * 2.0 - 1.0),
                    Y = (float)(rng.NextDouble() * 2.0 - 1.0),
                    Z = (float)(rng.NextDouble() * 0.95 + 0.05)
                };
            }
            return arr;
        }

        public static void Shutdown()
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                lock (Slots[i].Sync)
                {
                    Slots[i].ClearLocked();
                    Slots[i].LoadedSpec = "";
                    Slots[i].LoadedPath = "";
                }
            }
        }

        static string ResolveWallpaperPath(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            string s = spec.Trim().Trim('"');
            if (File.Exists(s)) return s;
            string inDir = Path.Combine(AppPaths.WallpapersDir, s);
            if (File.Exists(inDir)) return inDir;
            string inApp = Path.Combine(AppPaths.AppDir, s);
            if (File.Exists(inApp)) return inApp;
            return null;
        }

        static void EnsureLoadedLocked(SlotState slot, string spec)
        {
            string norm = (spec ?? "matrix").Trim();
            string low = norm.ToLowerInvariant();
            if (low == "matrix" || low == "cybergrid" || low == "starfield" || low == "aurora" || low == "none")
            {
                if (slot.LoadedSpec != low)
                {
                    slot.ClearLocked();
                    slot.LoadedSpec = low;
                    slot.LoadedPath = "";
                }
                return;
            }

            string path = ResolveWallpaperPath(norm);
            if (string.IsNullOrEmpty(path))
            {
                if (slot.LoadedSpec != "missing:" + norm)
                {
                    slot.ClearLocked();
                    slot.LoadedSpec = "missing:" + norm;
                    slot.LoadedPath = "";
                }
                return;
            }

            DateTime wt = DateTime.MinValue;
            try { wt = File.GetLastWriteTimeUtc(path); } catch { }
            if (string.Equals(slot.LoadedPath, path, StringComparison.OrdinalIgnoreCase) && slot.LoadedWriteUtc == wt)
                return;

            slot.ClearLocked();
            slot.LoadedSpec = norm;
            slot.LoadedPath = path;
            slot.LoadedWriteUtc = wt;

            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext == ".mp4" || ext == ".mov" || ext == ".wmv" || ext == ".avi" || ext == ".mkv")
            {
                try
                {
                    var dec = new MfVideoDecoder(path);
                    if (dec.IsValid)
                    {
                        slot.VideoDecoder = dec;
                        NullLog.Write("LiveWallpaper: Loaded video " + Path.GetFileName(path) + " (" + dec.Width + "x" + dec.Height + ")");
                    }
                    else
                    {
                        dec.Dispose();
                        NullLog.Write("LiveWallpaper: Could not decode video " + Path.GetFileName(path) + " (falling back to Matrix)");
                    }
                }
                catch (Exception ex)
                {
                    NullLog.Write("LiveWallpaper: Video error (" + ex.Message + ")");
                }
                return;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms))
                {
                    int frameCount = 1;
                    bool isAnimated = false;
                    try
                    {
                        var dims = img.FrameDimensionsList;
                        for (int i = 0; i < dims.Length; i++)
                        {
                            if (dims[i] == FrameDimension.Time.Guid)
                            {
                                frameCount = Math.Max(1, img.GetFrameCount(FrameDimension.Time));
                                isAnimated = frameCount > 1;
                                break;
                            }
                        }
                    }
                    catch { frameCount = 1; }

                    int[] delays = new int[frameCount];
                    for (int i = 0; i < frameCount; i++) delays[i] = 40;
                    if (isAnimated)
                    {
                        try
                        {
                            var prop = img.GetPropertyItem(0x5100);
                            if (prop != null && prop.Value != null)
                            {
                                for (int i = 0; i < frameCount && (i * 4 + 3) < prop.Value.Length; i++)
                                {
                                    int cs = BitConverter.ToInt32(prop.Value, i * 4);
                                    delays[i] = Math.Max(20, cs * 10);
                                }
                            }
                        }
                        catch { }
                    }

                    int maxDim = isAnimated ? 960 : 1920;
                    int dstW = img.Width;
                    int dstH = img.Height;
                    if (dstW > maxDim || dstH > maxDim)
                    {
                        double sc = Math.Min((double)maxDim / dstW, (double)maxDim / dstH);
                        dstW = Math.Max(1, (int)Math.Round(dstW * sc));
                        dstH = Math.Max(1, (int)Math.Round(dstH * sc));
                    }

                    int capFrames = Math.Min(frameCount, 240);
                    int total = 0;
                    for (int i = 0; i < capFrames; i++)
                    {
                        if (isAnimated) img.SelectActiveFrame(FrameDimension.Time, i);
                        var frame = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
                        using (var fg = Graphics.FromImage(frame))
                        {
                            fg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            fg.DrawImage(img, 0, 0, dstW, dstH);
                        }
                        slot.GifFrames.Add(frame);
                        slot.GifDelaysMs.Add(delays[i]);
                        total += delays[i];
                    }
                    slot.GifTotalMs = Math.Max(40, total);
                    NullLog.Write("LiveWallpaper: Loaded " + Path.GetFileName(path) + " (" + capFrames + " frame" + (capFrames == 1 ? "" : "s") + ")");
                }
            }
            catch (Exception ex)
            {
                NullLog.Write("LiveWallpaper: Image load failed (" + ex.Message + ")");
            }
        }

        public static bool Render(Graphics g, int w, int h, Config cfg, Color cyan, Color iceWhite, float modeScale, bool isWide, bool isMusicMode = false)
        {
            int slotIdx = GetSlotIndex(cfg, isWide, isMusicMode);
            SlotState slot = Slots[slotIdx];
            string effWp = cfg != null ? cfg.GetEffectiveWallpaper(isWide, isMusicMode) : "matrix";
            int effOp = cfg != null ? cfg.GetEffectiveOpacity(isWide) : 75;
            string spec = !string.IsNullOrWhiteSpace(effWp) ? effWp.Trim() : "matrix";
            string low = spec.ToLowerInvariant();
            float op = effOp / 75f;
            float alpha = Math.Max(0.20f, Math.Min(1.0f, op));

            // Release slot 1 media if we returned to Duplicate or shared wallpaper
            if (slotIdx == 0 && Slots[1].LoadedSpec.Length > 0 && (cfg == null || !cfg.IsSplitMode || string.Equals(cfg.TrofeoWallpaper, cfg.LovingWallpaper, StringComparison.OrdinalIgnoreCase)))
            {
                lock (Slots[1].Sync) { Slots[1].ClearLocked(); Slots[1].LoadedSpec = ""; Slots[1].LoadedPath = ""; }
            }

            if (low == "none")
            {
                lock (slot.Sync) { EnsureLoadedLocked(slot, "none"); slot.SmoothedLuma = 0.02f; slot.LastBrightState = false; }
                return true;
            }
            if (low == "matrix")
            {
                lock (slot.Sync) { EnsureLoadedLocked(slot, "matrix"); slot.SmoothedLuma = 0.06f; slot.LastBrightState = false; }
                return false;
            }
            if (low == "cybergrid")
            {
                lock (slot.Sync) { EnsureLoadedLocked(slot, "cybergrid"); slot.SmoothedLuma = 0.10f; slot.LastBrightState = false; }
                RenderCyberGrid(g, w, h, cyan, iceWhite, alpha);
                return true;
            }
            if (low == "starfield")
            {
                lock (slot.Sync) { EnsureLoadedLocked(slot, "starfield"); slot.SmoothedLuma = 0.08f; slot.LastBrightState = false; }
                RenderStarfield(g, w, h, cyan, iceWhite, alpha);
                return true;
            }
            if (low == "aurora")
            {
                lock (slot.Sync) { EnsureLoadedLocked(slot, "aurora"); slot.SmoothedLuma = 0.12f; slot.LastBrightState = false; }
                RenderAurora(g, w, h, cyan, alpha);
                return true;
            }

            MfVideoDecoder activeDec = null;
            Bitmap activeGifFrame = null;
            lock (slot.Sync)
            {
                EnsureLoadedLocked(slot, spec);
                if (slot.VideoDecoder != null && slot.VideoDecoder.IsValid)
                {
                    activeDec = slot.VideoDecoder;
                }
                else if (slot.GifFrames.Count > 0)
                {
                    int idx = 0;
                    if (slot.GifFrames.Count > 1 && slot.GifTotalMs > 0)
                    {
                        long t = Clock.ElapsedMilliseconds % slot.GifTotalMs;
                        int acc = 0;
                        for (int i = 0; i < slot.GifDelaysMs.Count; i++)
                        {
                            acc += slot.GifDelaysMs[i];
                            if (t < acc) { idx = i; break; }
                        }
                    }
                    activeGifFrame = slot.GifFrames[idx];
                }
            }

            if (activeDec != null)
            {
                // Update slot luminance from decoder's precomputed value (zero LockBits on render thread!)
                float effLuma = activeDec.FrameLuminance * alpha;
                slot.SmoothedLuma = slot.SmoothedLuma * 0.72f + effLuma * 0.28f;
                if (!slot.LastBrightState && slot.SmoothedLuma >= 0.45f) slot.LastBrightState = true;
                else if (slot.LastBrightState && slot.SmoothedLuma <= 0.37f) slot.LastBrightState = false;

                activeDec.DrawCurrentFrame(g, w, h, alpha, (gg, bmp, dw, dh, al) => DrawCoverBitmap(slot, gg, bmp, dw, dh, al, false));
                return true;
            }
            if (activeGifFrame != null)
            {
                lock (slot.Sync)
                {
                    if (slot.GifFrames.Count == 1 && slot.GifFrames[0] == activeGifFrame)
                    {
                        // Pre-crop & cache exact target size once so static PNG/JPG draws in <1ms!
                        Bitmap cached = isWide ? slot.CachedWideStatic : slot.CachedSquareStatic;
                        if (cached == null || cached.Width != w || cached.Height != h)
                        {
                            if (cached != null) cached.Dispose();
                            cached = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                            using (var cg = Graphics.FromImage(cached))
                                DrawCoverBitmap(slot, cg, activeGifFrame, w, h, 1.0f, true);
                            if (isWide) slot.CachedWideStatic = cached;
                            else slot.CachedSquareStatic = cached;
                        }
                        GraphicsState st = g.Save();
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImageUnscaled(cached, 0, 0);
                        g.CompositingMode = CompositingMode.SourceOver;
                        if (alpha < 0.99f)
                        {
                            int dimAlpha = Math.Max(0, Math.Min(235, (int)((1.0f - alpha) * 255f)));
                            using (var dim = new SolidBrush(Color.FromArgb(dimAlpha, 3, 9, 13)))
                                g.FillRectangle(dim, 0, 0, w, h);
                        }
                        g.Restore(st);
                    }
                    else if (slot.GifFrames.Contains(activeGifFrame))
                    {
                        DrawCoverBitmap(slot, g, activeGifFrame, w, h, alpha, true);
                    }
                }
                return true;
            }
            return false;
        }

        static void DrawCoverBitmap(SlotState slot, Graphics g, Bitmap src, int dstW, int dstH, float alpha, bool sampleLuma)
        {
            if (src == null || src.Width <= 0 || src.Height <= 0) return;
            float srcAspect = (float)src.Width / src.Height;
            float dstAspect = (float)dstW / dstH;
            int sx = 0, sy = 0, sw = src.Width, sh = src.Height;
            if (srcAspect > dstAspect)
            {
                sw = Math.Max(1, (int)Math.Round(src.Height * dstAspect));
                sx = (src.Width - sw) / 2;
            }
            else if (srcAspect < dstAspect)
            {
                sh = Math.Max(1, (int)Math.Round(src.Width / dstAspect));
                sy = (src.Height - sh) / 2;
            }

            if (sampleLuma)
                UpdateLuminanceFromBitmap(slot, src, sx, sy, sw, sh, alpha);

            GraphicsState st = g.Save();
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = sampleLuma ? InterpolationMode.Bilinear : InterpolationMode.Low;
            g.DrawImage(src, new Rectangle(0, 0, dstW, dstH), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            if (alpha < 0.99f)
            {
                int dimAlpha = Math.Max(0, Math.Min(235, (int)((1.0f - alpha) * 255f)));
                using (var dim = new SolidBrush(Color.FromArgb(dimAlpha, 3, 9, 13)))
                    g.FillRectangle(dim, 0, 0, dstW, dstH);
            }
            g.Restore(st);
        }

        static void RenderCyberGrid(Graphics g, int w, int h, Color cyan, Color iceWhite, float alpha)
        {
            double t = Clock.Elapsed.TotalSeconds;
            float horizonY = h * 0.44f;
            float cx = w * 0.5f;

            using (var sky = new LinearGradientBrush(
                new PointF(0, 0), new PointF(0, horizonY + 30),
                Color.FromArgb((int)(28 * alpha), cyan),
                Color.FromArgb((int)(95 * alpha), cyan)))
            {
                g.FillRectangle(sky, 0, 0, w, horizonY + 12);
            }

            using (var hGlow = new Pen(Color.FromArgb((int)(180 * alpha), iceWhite), 2.2f))
                g.DrawLine(hGlow, 0, horizonY, w, horizonY);

            int vLines = w > 900 ? 22 : 12;
            using (var vPen = new Pen(Color.FromArgb((int)(120 * alpha), cyan), 1.4f))
            {
                for (int i = -vLines; i <= vLines; i++)
                {
                    float topX = cx + i * (w / (float)vLines) * 0.35f;
                    float botX = cx + i * (w / (float)vLines) * 1.85f;
                    g.DrawLine(vPen, topX, horizonY, botX, h);
                }
            }

            int hLines = 12;
            float scroll = (float)((t * 0.48) % 1.0);
            for (int i = 0; i < hLines; i++)
            {
                float p = (i + scroll) / hLines;
                float eased = p * p;
                float y = horizonY + eased * (h - horizonY);
                int a = (int)((45 + 150 * eased) * alpha);
                using (var pPen = new Pen(Color.FromArgb(Math.Min(255, a), cyan), 1.2f + eased * 1.4f))
                    g.DrawLine(pPen, 0, y, w, y);
            }
        }

        static void RenderStarfield(Graphics g, int w, int h, Color cyan, Color iceWhite, float alpha)
        {
            double t = Clock.Elapsed.TotalSeconds;
            float cx = w * 0.5f;
            float cy = h * 0.5f;
            float scale = Math.Max(w, h) * 0.62f;

            for (int i = 0; i < Stars.Length; i++)
            {
                float z = (float)(Stars[i].Z - (t * 0.32) % 1.0);
                if (z <= 0.02f) z += 1.0f;
                float pz = Math.Min(1.0f, z + 0.045f);

                float sx = cx + (Stars[i].X / z) * scale;
                float sy = cy + (Stars[i].Y / z) * scale;
                float px = cx + (Stars[i].X / pz) * scale;
                float py = cy + (Stars[i].Y / pz) * scale;

                if (sx < -40 || sx > w + 40 || sy < -40 || sy > h + 40) continue;

                float bright = Math.Max(0.15f, Math.Min(1.0f, 1.0f - z));
                int a = Math.Min(255, (int)((60 + 195 * bright) * alpha));
                Color c = (i % 3 == 0) ? Color.FromArgb(a, iceWhite) : Color.FromArgb(a, cyan);
                using (var pen = new Pen(c, 1.0f + bright * 2.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, px, py, sx, sy);
                }
            }
        }

        static void RenderAurora(Graphics g, int w, int h, Color cyan, float alpha)
        {
            double t = Clock.Elapsed.TotalSeconds;
            Color green = Color.FromArgb(0, 255, 110);
            Color deepBlue = Color.FromArgb(0, 110, 255);
            Color[] colors = { cyan, green, deepBlue, cyan };
            int steps = w > 900 ? 64 : 32;

            for (int band = 0; band < 4; band++)
            {
                var pts = new PointF[steps + 1];
                float baseY = h * (0.24f + band * 0.17f);
                float amp = h * (0.14f + (band % 2) * 0.06f);
                double freq = 2.6 + band * 0.7;
                double speed = 0.65 + band * 0.22;

                for (int i = 0; i <= steps; i++)
                {
                    float nx = i / (float)steps;
                    float y = baseY
                        + (float)Math.Sin(nx * freq * Math.PI + t * speed + band * 1.4) * amp
                        + (float)Math.Cos(nx * (freq * 1.7) * Math.PI - t * speed * 0.7) * (amp * 0.35f);
                    pts[i] = new PointF(nx * w, y);
                }

                int a1 = Math.Min(255, (int)(38 * alpha));
                int a2 = Math.Min(255, (int)(92 * alpha));
                using (var wide = new Pen(Color.FromArgb(a1, colors[band]), h * 0.16f))
                using (var core = new Pen(Color.FromArgb(a2, colors[band]), h * 0.032f))
                {
                    wide.LineJoin = LineJoin.Round;
                    core.LineJoin = LineJoin.Round;
                    g.DrawCurve(wide, pts, 0.5f);
                    g.DrawCurve(core, pts, 0.5f);
                }
            }
        }
    }

    // =========================================================================
    // NATIVE WINDOWS MEDIA FOUNDATION VIDEO DECODER (MP4 / MOV / WMV / AVI)
    // =========================================================================
    sealed class MfVideoDecoder : IDisposable
    {
        const uint MF_VERSION = 0x00020070;
        const int MF_SOURCE_READER_FIRST_VIDEO_STREAM = unchecked((int)0xFFFFFFFC);
        const int MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
        const int MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000020;

        static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new Guid("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
        static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        static readonly Guid MF_MT_SUBTYPE = new Guid("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652C33D-D6B2-4012-B834-72030849A37D");
        static readonly Guid MF_MT_DEFAULT_STRIDE = new Guid("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00AA00389B71");
        static readonly Guid MFVideoFormat_RGB32 = new Guid("00000016-0000-0010-8000-00AA00389B71");

        [DllImport("mfplat.dll", PreserveSig = true)]
        static extern int MFStartup(uint version, uint dwFlags);

        [DllImport("mfplat.dll", PreserveSig = true)]
        static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

        [DllImport("mfplat.dll", PreserveSig = true)]
        static extern int MFCreateMediaType(out IMFMediaType ppMFType);

        [DllImport("mfreadwrite.dll", PreserveSig = true)]
        static extern int MFCreateSourceReaderFromURL([MarshalAs(UnmanagedType.LPWStr)] string pwszURL, IMFAttributes pAttributes, out IMFSourceReader ppSourceReader);

        [StructLayout(LayoutKind.Sequential)]
        struct PropVariant
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public long hVal;
        }

        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        }

        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaType : IMFAttributes
        {
            [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
            [PreserveSig] new int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem(ref Guid guidKey, IntPtr value);
            [PreserveSig] new int DeleteItem(ref Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] new int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
            [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
            [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(int cbCurrentLength);
            [PreserveSig] int GetMaxLength(out int pcbMaxLength);
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSample : IMFAttributes
        {
            [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
            [PreserveSig] new int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem(ref Guid guidKey, IntPtr value);
            [PreserveSig] new int DeleteItem(ref Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] new int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        }

        [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(int dwStreamIndex, out bool pfSelected);
            [PreserveSig] int SetStreamSelection(int dwStreamIndex, bool fSelected);
            [PreserveSig] int GetNativeMediaType(int dwStreamIndex, int dwMediaTypeIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int GetCurrentMediaType(int dwStreamIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int SetCurrentMediaType(int dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
            [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, ref PropVariant varPosition);
            [PreserveSig] int ReadSample(int dwStreamIndex, int dwControlFlags, out int pdwActualStreamIndex, out int pdwStreamFlags, out long pllTimestamp, out IMFSample ppSample);
            [PreserveSig] int Flush(int dwStreamIndex);
            [PreserveSig] int GetServiceForStream(int dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
            [PreserveSig] int GetPresentationAttribute(int dwStreamIndex, ref Guid guidAttribute, IntPtr pvarAttribute);
        }

        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
        static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr count);

        static bool mfInitialized;
        readonly string filePath;
        readonly object frameLock = new object();
        readonly ManualResetEventSlim readyEvent = new ManualResetEventSlim(false);
        Bitmap currentFrame;
        Bitmap backFrame;
        Bitmap rawTemp;
        Thread worker;
        volatile bool stop;
        public volatile bool IsValid;
        public volatile float FrameLuminance = 0.15f;
        public int Width { get; private set; }
        public int Height { get; private set; }

        public MfVideoDecoder(string path)
        {
            filePath = path;
            worker = new Thread(DecodeLoop) { IsBackground = true, Name = "MfVideoWallpaper" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            readyEvent.Wait(2500);
        }

        public void DrawCurrentFrame(Graphics g, int w, int h, float alpha, Action<Graphics, Bitmap, int, int, float> drawFn)
        {
            lock (frameLock)
            {
                if (currentFrame != null) drawFn(g, currentFrame, w, h, alpha);
            }
        }

        void DecodeLoop()
        {
            IMFSourceReader reader = null;
            try
            {
                if (!mfInitialized)
                {
                    if (MFStartup(MF_VERSION, 0) == 0) mfInitialized = true;
                }

                IMFAttributes attrs;
                if (MFCreateAttributes(out attrs, 1) != 0) return;
                try
                {
                    Guid gProc = MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING;
                    attrs.SetUINT32(ref gProc, 1);
                    if (MFCreateSourceReaderFromURL(filePath, attrs, out reader) != 0 || reader == null) return;
                }
                finally { Marshal.ReleaseComObject(attrs); }

                IMFMediaType outType;
                if (MFCreateMediaType(out outType) != 0) return;
                try
                {
                    Guid gMaj = MF_MT_MAJOR_TYPE, gVid = MFMediaType_Video;
                    Guid gSub = MF_MT_SUBTYPE, gRgb = MFVideoFormat_RGB32;
                    outType.SetGUID(ref gMaj, ref gVid);
                    outType.SetGUID(ref gSub, ref gRgb);
                    if (reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, outType) != 0) return;
                }
                finally { Marshal.ReleaseComObject(outType); }

                int w = 0, h = 0, stride = 0;
                ReadFormat(reader, out w, out h, out stride);
                if (w <= 0 || h <= 0) return;
                Width = w;
                Height = h;
                IsValid = true;
                readyEvent.Set();

                var sw = Stopwatch.StartNew();
                long firstTs = long.MinValue;
                long lastDecodeMs = -1000;
                long lastLumaMs = -1000;

                while (!stop)
                {
                    int actualIdx, flags;
                    long ts;
                    IMFSample sample;
                    int hr = reader.ReadSample(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, out actualIdx, out flags, out ts, out sample);
                    if (hr != 0)
                    {
                        Thread.Sleep(50);
                        continue;
                    }

                    if ((flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                    {
                        ReadFormat(reader, out w, out h, out stride);
                        if (w > 0 && h > 0)
                        {
                            Width = w;
                            Height = h;
                        }
                    }

                    if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        if (sample != null) Marshal.ReleaseComObject(sample);
                        Guid gEmpty = Guid.Empty;
                        var pv = new PropVariant { vt = 20, hVal = 0 };
                        reader.SetCurrentPosition(ref gEmpty, ref pv);
                        firstTs = long.MinValue;
                        lastDecodeMs = -1000;
                        sw.Restart();
                        continue;
                    }

                    if (sample == null) continue;
                    try
                    {
                        if (firstTs == long.MinValue)
                        {
                            firstTs = ts;
                            sw.Restart();
                        }
                        else
                        {
                            double targetMs = (ts - firstTs) / 10000.0;
                            double waitMs = targetMs - sw.Elapsed.TotalMilliseconds;
                            if (waitMs > 2.0 && waitMs < 500.0)
                                Thread.Sleep((int)waitMs);
                        }

                        // Cap decode uploads to ~25 FPS so 60 FPS videos don't starve display threads
                        long nowMs = sw.ElapsedMilliseconds;
                        if (nowMs - lastDecodeMs < 36) continue;
                        lastDecodeMs = nowMs;

                        IMFMediaBuffer buf;
                        if (sample.ConvertToContiguousBuffer(out buf) == 0 && buf != null)
                        {
                            try
                            {
                                IntPtr ptr;
                                int maxLen, curLen;
                                if (buf.Lock(out ptr, out maxLen, out curLen) == 0)
                                {
                                    try
                                    {
                                        int absStride = Math.Abs(stride);
                                        if (absStride < w * 4) absStride = w * 4;
                                        if (curLen >= absStride * h)
                                        {
                                            bool bottomUp = stride < 0;
                                            if (nowMs - lastLumaMs >= 250)
                                            {
                                                lastLumaMs = nowMs;
                                                double sum = 0;
                                                for (int ry = 0; ry < 6; ry++)
                                                {
                                                    int py = (int)((ry + 0.5) * h / 6.0);
                                                    int srcY = bottomUp ? (h - 1 - py) : py;
                                                    IntPtr rp = IntPtr.Add(ptr, srcY * absStride);
                                                    for (int rx = 0; rx < 10; rx++)
                                                    {
                                                        int px = (int)((rx + 0.5) * w / 10.0) * 4;
                                                        byte b = Marshal.ReadByte(rp, px);
                                                        byte g = Marshal.ReadByte(rp, px + 1);
                                                        byte r = Marshal.ReadByte(rp, px + 2);
                                                        sum += (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                                                    }
                                                }
                                                FrameLuminance = (float)(sum / 60.0);
                                            }

                                            int outW = w, outH = h;
                                            if (outW > 768)
                                            {
                                                outH = Math.Max(1, (int)Math.Round(h * (768.0 / w)));
                                                outW = 768;
                                            }

                                            if (outW == w && outH == h)
                                            {
                                                if (backFrame == null || backFrame.Width != w || backFrame.Height != h)
                                                {
                                                    if (backFrame != null) backFrame.Dispose();
                                                    backFrame = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                                                }
                                                var bd = backFrame.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                                                try
                                                {
                                                    UIntPtr rowBytes = (UIntPtr)(w * 4);
                                                    for (int y = 0; y < h; y++)
                                                    {
                                                        int srcY = bottomUp ? (h - 1 - y) : y;
                                                        CopyMemory(IntPtr.Add(bd.Scan0, y * bd.Stride), IntPtr.Add(ptr, srcY * absStride), rowBytes);
                                                    }
                                                }
                                                finally { backFrame.UnlockBits(bd); }
                                            }
                                            else
                                            {
                                                if (rawTemp == null || rawTemp.Width != w || rawTemp.Height != h)
                                                {
                                                    if (rawTemp != null) rawTemp.Dispose();
                                                    rawTemp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                                                }
                                                var bd = rawTemp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                                                try
                                                {
                                                    UIntPtr rowBytes = (UIntPtr)(w * 4);
                                                    for (int y = 0; y < h; y++)
                                                    {
                                                        int srcY = bottomUp ? (h - 1 - y) : y;
                                                        CopyMemory(IntPtr.Add(bd.Scan0, y * bd.Stride), IntPtr.Add(ptr, srcY * absStride), rowBytes);
                                                    }
                                                }
                                                finally { rawTemp.UnlockBits(bd); }

                                                if (backFrame == null || backFrame.Width != outW || backFrame.Height != outH)
                                                {
                                                    if (backFrame != null) backFrame.Dispose();
                                                    backFrame = new Bitmap(outW, outH, PixelFormat.Format32bppRgb);
                                                }
                                                using (var sg = Graphics.FromImage(backFrame))
                                                {
                                                    sg.CompositingMode = CompositingMode.SourceCopy;
                                                    sg.InterpolationMode = InterpolationMode.Bilinear;
                                                    sg.DrawImage(rawTemp, 0, 0, outW, outH);
                                                }
                                            }

                                            lock (frameLock)
                                            {
                                                Bitmap tmp = currentFrame;
                                                currentFrame = backFrame;
                                                backFrame = tmp;
                                            }
                                        }
                                    }
                                    finally { buf.Unlock(); }
                                }
                            }
                            finally { Marshal.ReleaseComObject(buf); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(sample); }
                }
            }
            catch { }
            finally
            {
                readyEvent.Set();
                if (reader != null) { try { Marshal.ReleaseComObject(reader); } catch { } }
            }
        }

        static void ReadFormat(IMFSourceReader reader, out int w, out int h, out int stride)
        {
            w = 0; h = 0; stride = 0;
            IMFMediaType curType;
            if (reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out curType) != 0 || curType == null) return;
            try
            {
                Guid gSize = MF_MT_FRAME_SIZE;
                ulong packed;
                if (curType.GetUINT64(ref gSize, out packed) == 0)
                {
                    w = (int)(packed >> 32);
                    h = (int)(packed & 0xFFFFFFFF);
                }
                Guid gStride = MF_MT_DEFAULT_STRIDE;
                uint uStride;
                if (curType.GetUINT32(ref gStride, out uStride) == 0)
                    stride = unchecked((int)uStride);
                else
                    stride = w * 4;
            }
            finally { Marshal.ReleaseComObject(curType); }
        }

        public void Dispose()
        {
            stop = true;
            try { if (worker != null && worker.IsAlive) worker.Join(800); } catch { }
            lock (frameLock)
            {
                if (currentFrame != null) { currentFrame.Dispose(); currentFrame = null; }
                if (backFrame != null) { backFrame.Dispose(); backFrame = null; }
                if (rawTemp != null) { rawTemp.Dispose(); rawTemp = null; }
            }
            readyEvent.Dispose();
        }
    }

    static class Renderer
    {
        static readonly Color DarkIceWhite = Color.FromArgb(230, 255, 255);
        static readonly Color DarkIceDim = Color.FromArgb(158, 216, 230);
        static readonly Color LightInkPrimary = Color.FromArgb(8, 20, 30);
        static readonly Color LightInkDim = Color.FromArgb(24, 58, 74);
        static Color IceWhite { get { return activeBrightBg ? LightInkPrimary : DarkIceWhite; } }
        static Color IceDim { get { return activeBrightBg ? LightInkDim : DarkIceDim; } }
        static readonly Color DarkBase = Color.FromArgb(3, 9, 13);
        static readonly MatrixRain Matrix = new MatrixRain(480, 480, 23);
        static readonly MatrixRain WideMatrix = new MatrixRain(1920, 462, 42);
        [ThreadStatic] static float activeCardAlphaScale;
        [ThreadStatic] static bool activeBrightBg;
        [ThreadStatic] static bool activeHasCustomWp;
        [ThreadStatic] static bool skipBackgroundDraw;
        [ThreadStatic] static bool activeIsMusicMode;
        [ThreadStatic] static Bitmap cachedUiLayer;

        static float ComputeUiOverlayAlpha(Config cfg, bool isWide)
        {
            if (cfg == null) return 1.0f;
            string effWp = cfg.GetEffectiveWallpaper(isWide, activeIsMusicMode);
            string wp = !string.IsNullOrWhiteSpace(effWp) ? effWp.Trim().ToLowerInvariant() : "matrix";
            if (wp == "matrix" || wp == "none") return 1.0f;
            int effOp = cfg.GetEffectiveOpacity(isWide);
            if (effOp <= 75) return 1.0f;
            float t = Math.Max(0f, Math.Min(1f, (effOp - 75f) / 25f));
            return 1.0f - t * 0.78f;
        }

        static Bitmap GetUiLayer(int w, int h)
        {
            if (cachedUiLayer == null || cachedUiLayer.Width != w || cachedUiLayer.Height != h)
            {
                if (cachedUiLayer != null) cachedUiLayer.Dispose();
                cachedUiLayer = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            }
            return cachedUiLayer;
        }

        static void ClearCanvas(Graphics g)
        {
            if (!skipBackgroundDraw) g.Clear(DarkBase);
        }

        static Color ResolveAdaptiveAccent(Config cfg, bool isWide)
        {
            Color baseCol = cfg != null ? cfg.ThemeColor : Color.FromArgb(0, 255, 255);
            string effWp = cfg != null ? cfg.GetEffectiveWallpaper(isWide, activeIsMusicMode) : "matrix";
            string wp = !string.IsNullOrWhiteSpace(effWp) ? effWp.Trim().ToLowerInvariant() : "matrix";
            bool custom = wp != "matrix" && wp != "none" && wp != "cybergrid" && wp != "starfield" && wp != "aurora";
            activeHasCustomWp = custom;
            activeBrightBg = custom && LiveWallpaperEngine.IsBrightBackgroundFor(cfg, isWide, activeIsMusicMode);
            if (!activeBrightBg) return baseCol;
            return Color.FromArgb(
                Math.Max(0, Math.Min(255, (int)(baseCol.R * 0.38f))),
                Math.Max(0, Math.Min(255, (int)(baseCol.G * 0.44f))),
                Math.Max(0, Math.Min(255, (int)(baseCol.B * 0.50f))));
        }

        static void RenderBackground(Graphics g, int w, int h, Config cfg, Color cyan, float matrixIntensity, bool isWide)
        {
            if (skipBackgroundDraw) return;
            string effWp = cfg != null ? cfg.GetEffectiveWallpaper(isWide, activeIsMusicMode) : "matrix";
            int effOp = cfg != null ? cfg.GetEffectiveOpacity(isWide) : 75;
            string wp = !string.IsNullOrWhiteSpace(effWp) ? effWp.Trim().ToLowerInvariant() : "matrix";
            bool isRichWallpaper = wp != "matrix" && wp != "none";
            if (isRichWallpaper)
            {
                float op = Math.Max(0.20f, Math.Min(1.0f, effOp / 100f));
                activeCardAlphaScale = 0.90f - op * 0.54f;
            }
            else
            {
                activeCardAlphaScale = 1.0f;
            }

            if (!LiveWallpaperEngine.Render(g, w, h, cfg, cyan, DarkIceWhite, matrixIntensity, isWide, activeIsMusicMode))
            {
                activeCardAlphaScale = 1.0f;
                activeBrightBg = false;
                activeHasCustomWp = false;
                float op = effOp / 75f;
                float scaled = Math.Max(0.25f, Math.Min(1.25f, matrixIntensity * op));
                if (isWide) WideMatrix.Render(g, cyan, DarkIceWhite, scaled);
                else Matrix.Render(g, cyan, DarkIceWhite, scaled);
            }
        }
        static readonly Dictionary<string, Font> FontCache = new Dictionary<string, Font>();
        static readonly object FontLock = new object();
        public static readonly StringFormat TypoFormat = CreateTypoFormat();

        static StringFormat CreateTypoFormat()
        {
            var sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            sf.Trimming = StringTrimming.None;
            return sf;
        }

        public static Font GetFont(string family, float pixelSize, FontStyle style = FontStyle.Regular)
        {
            string key = family + "|" + pixelSize.ToString("0.0", CultureInfo.InvariantCulture) + "|" + (int)style;
            lock (FontLock)
            {
                Font f;
                if (FontCache.TryGetValue(key, out f)) return f;
                try { f = new Font(family, pixelSize, style, GraphicsUnit.Pixel); }
                catch
                {
                    try { f = new Font("Segoe UI", pixelSize, style, GraphicsUnit.Pixel); }
                    catch { f = new Font(FontFamily.GenericSansSerif, pixelSize, style, GraphicsUnit.Pixel); }
                }
                FontCache[key] = f;
                return f;
            }
        }

        static SizeF MeasureSmoothText(Graphics g, string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return SizeF.Empty;
            return g.MeasureString(text, font, new PointF(0f, 0f), TypoFormat);
        }

        static void DrawSmoothText(Graphics g, string text, Font font, Color color, float x, float y)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (activeHasCustomWp && color.A >= 180)
            {
                Color shadowCol = activeBrightBg
                    ? Color.FromArgb(145, 245, 252, 255)
                    : Color.FromArgb(165, 2, 8, 12);
                using (var shBr = new SolidBrush(shadowCol))
                    g.DrawString(text, font, shBr, x + 1.2f, y + 1.2f, TypoFormat);
            }
            using (var br = new SolidBrush(color))
                g.DrawString(text, font, br, x, y, TypoFormat);
        }

        static void DrawSmoothTextCentered(Graphics g, string text, Font font, Color color, float centerX, float y)
        {
            if (string.IsNullOrEmpty(text)) return;
            SizeF sz = MeasureSmoothText(g, text, font);
            DrawSmoothText(g, text, font, color, centerX - sz.Width * 0.5f, y);
        }

        static void DrawSmoothTextRight(Graphics g, string text, Font font, Color color, float rightX, float y)
        {
            if (string.IsNullOrEmpty(text)) return;
            SizeF sz = MeasureSmoothText(g, text, font);
            DrawSmoothText(g, text, font, color, rightX - sz.Width, y);
        }

        static string lastMarqueeTitle = "";
        static DateTime marqueeStart = DateTime.UtcNow;

        static void DrawMusicTextLine(Graphics g, string text, float ptSize, FontStyle style, Color color, int x, int y, int maxWidth, bool isTitle)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (TextScriptHelper.HasNonLatinScript(text))
            {
                string family = TextScriptHelper.ContainsKhmer(text) ? "Khmer UI" : "Segoe UI";
                using (var uf = new Font(family, ptSize * 1.15f, style, GraphicsUnit.Pixel))
                {
                    int h = (int)Math.Ceiling(ptSize * 1.75f);
                    TextFormatFlags tff = TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                    TextRenderer.DrawText(g, text, uf, new Rectangle(x, y, maxWidth, h), color, tff);
                }
                return;
            }
            string latFamily = (style == FontStyle.Bold || isTitle) ? "Bahnschrift SemiBold" : "Bahnschrift";
            DrawSmoothMarquee(g, text, GetFont(latFamily, ptSize), color, x, y, maxWidth);
        }

        static void DrawSmoothMarquee(Graphics g, string text, Font font, Color color, int x, int y, int maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return;
            SizeF sz = MeasureSmoothText(g, text, font);
            int lineH = Math.Max((int)Math.Ceiling(font.GetHeight(g)), (int)Math.Ceiling(sz.Height)) + 4;
            if (sz.Width <= maxWidth)
            {
                GraphicsState stFit = g.Save();
                g.SetClip(new Rectangle(x, y - 2, maxWidth, lineH + 2));
                DrawSmoothText(g, text, font, color, x, y);
                g.Restore(stFit);
                return;
            }

            string loopStr = text + "     ";
            float loopW = Math.Max(1f, MeasureSmoothText(g, loopStr, font).Width);
            double elapsed = (DateTime.UtcNow - marqueeStart).TotalSeconds;
            float offsetPx = (float)((elapsed * 42.0) % loopW);

            GraphicsState st = g.Save();
            g.SetClip(new Rectangle(x, y - 2, maxWidth, lineH + 2));
            DrawSmoothText(g, loopStr, font, color, x - offsetPx, y);
            DrawSmoothText(g, loopStr, font, color, x - offsetPx + loopW, y);
            g.Restore(st);
        }

        static void DrawHudCard(Graphics g, Rectangle rect, int radius, Color accent, int fillAlpha = 158)
        {
            float scale = activeCardAlphaScale > 0f ? activeCardAlphaScale : 1.0f;
            int effAlpha = Math.Max(42, Math.Min(235, (int)Math.Round(fillAlpha * scale)));
            Color fillCol = activeBrightBg
                ? Color.FromArgb(Math.Min(135, effAlpha + 26), 238, 249, 255)
                : Color.FromArgb(effAlpha, 4, 15, 20);
            using (GraphicsPath gp = RoundedRect(rect, radius))
            {
                using (var br = new SolidBrush(fillCol)) g.FillPath(br, gp);
                using (var glowPen = new Pen(Color.FromArgb(activeBrightBg ? 55 : 30, accent), 3f)) g.DrawPath(glowPen, gp);
                using (var pen = new Pen(Color.FromArgb(activeBrightBg ? 210 : 168, accent), 1.5f)) g.DrawPath(pen, gp);
            }
            using (var sheenPen = new Pen(Color.FromArgb(activeBrightBg ? 95 : 40, DarkIceWhite), 1f))
                g.DrawLine(sheenPen, rect.X + radius, rect.Y + 1, rect.Right - radius, rect.Y + 1);
        }

        static void DrawProgressBar(Graphics g, Rectangle rect, float percent, Color trackColor, Color fillStart, Color fillEnd, int radius)
        {
            using (GraphicsPath trackGp = RoundedRect(rect, radius))
            using (var trkBr = new SolidBrush(trackColor))
                g.FillPath(trkBr, trackGp);

            float clamped = Math.Max(0f, Math.Min(100f, percent));
            int fillW = (int)Math.Round(rect.Width * clamped / 100.0);
            if (fillW <= 0) return;

            GraphicsState st = g.Save();
            using (GraphicsPath clipGp = RoundedRect(rect, radius))
            {
                g.SetClip(clipGp);
                g.SetClip(new Rectangle(rect.X, rect.Y, fillW, rect.Height), CombineMode.Intersect);
                using (var fillBr = new LinearGradientBrush(rect, fillStart, fillEnd, 0f))
                    g.FillRectangle(fillBr, rect.X, rect.Y, fillW, rect.Height);
            }
            g.Restore(st);
        }

        static void DrawWithBlur(Graphics g, Bitmap src, int w, int h, float blurAmount, float alpha)
        {
            float clampedAlpha = Math.Max(0f, Math.Min(1f, alpha));
            if (clampedAlpha <= 0.01f) return;

            float blur = Math.Max(0f, Math.Min(1f, blurAmount));
            Bitmap drawSrc = src;
            Bitmap downsampled = null;
            try
            {
                if (blur > 0.03f)
                {
                    // Progressive bilinear downsample produces a smooth frosted glass blur in <0.4ms
                    float scale = Math.Max(0.10f, 1.0f - blur * 0.86f);
                    int bw = Math.Max(28, (int)Math.Round(w * scale));
                    int bh = Math.Max(28, (int)Math.Round(h * scale));
                    downsampled = new Bitmap(bw, bh, PixelFormat.Format24bppRgb);
                    using (var bg = Graphics.FromImage(downsampled))
                    {
                        bg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        bg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        bg.DrawImage(src, 0, 0, bw, bh);
                    }
                    drawSrc = downsampled;
                }

                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                if (clampedAlpha >= 0.995f)
                {
                    g.DrawImage(drawSrc, 0, 0, w, h);
                }
                else
                {
                    var cm = new ColorMatrix { Matrix33 = clampedAlpha };
                    using (var attr = new ImageAttributes())
                    {
                        attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                        g.DrawImage(drawSrc, new Rectangle(0, 0, w, h), 0, 0, drawSrc.Width, drawSrc.Height, GraphicsUnit.Pixel, attr);
                    }
                }
            }
            finally
            {
                if (downsampled != null) downsampled.Dispose();
            }
        }

        public static Bitmap BlendFrames(Bitmap from, Bitmap to, float progress)
        {
            float t = Math.Max(0f, Math.Min(1f, progress));
            float eased = t * t * (3f - 2f * t);
            int w = to.Width, h = to.Height;

            // Outgoing UI softens into frosted blur as incoming UI sharpens out of blur
            float outBlur = Math.Min(1f, eased * 1.15f);
            float inBlur = Math.Max(0f, (1f - eased) * 0.95f);

            var blended = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(blended))
            {
                g.Clear(DarkBase);
                g.CompositingMode = CompositingMode.SourceOver;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                DrawWithBlur(g, from, w, h, outBlur, 1.0f - eased * 0.85f);
                DrawWithBlur(g, to, w, h, inBlur, eased);
            }
            return blended;
        }

        static void RenderSquareModeDispatch(Graphics g, int w, int h, Color accent, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio, ScreenMode mode)
        {
            if (mode == ScreenMode.PureWallpaper) RenderPureWallpaperScreen(g, w, h, accent, cfg, false);
            else if (mode == ScreenMode.ClockOnly) RenderSquareClockOnly(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.Vitals) RenderVitalsScreen(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.AlbumArt) RenderAlbumArtScreen(g, w, h, accent, cfg, sensors, media);
            else if (mode == ScreenMode.GamingThermals) RenderGamingThermalsScreen(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.Gaming) RenderGamingScreen(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.Music) RenderMusicScreen(g, w, h, accent, cfg, sensors, media, audio);
            else RenderDashboardScreen(g, w, h, accent, cfg, sensors);
        }

        static void RenderWideModeDispatch(Graphics g, int w, int h, Color accent, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio, ScreenMode mode)
        {
            if (mode == ScreenMode.PureWallpaper) RenderPureWallpaperScreen(g, w, h, accent, cfg, true);
            else if (mode == ScreenMode.ClockOnly) RenderWideClockOnly(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.Gaming) RenderWideGaming(g, w, h, accent, cfg, sensors);
            else if (mode == ScreenMode.Music) RenderWideMusic(g, w, h, accent, cfg, sensors, media, audio);
            else RenderWideDashboard(g, w, h, accent, cfg, sensors);
        }

        static void DrawThermalAlertIfHot(Graphics g, int w, int h, Config cfg, HardwareSensors sensors)
        {
            if (cfg == null || !cfg.IsSplitMode || sensors == null) return;
            float maxT = Math.Max(sensors.CpuTemp, sensors.GpuTemp);
            if (maxT < 82f) return;
            double pulse = 0.55 + 0.45 * Math.Sin(Environment.TickCount / 220.0);
            Color alert = maxT >= 88f ? Color.FromArgb(255, 56, 86) : Color.FromArgb(255, 175, 36);
            int ba = Math.Max(90, Math.Min(255, (int)(240 * pulse)));
            using (var pen = new Pen(Color.FromArgb(ba, alert), 4f))
                g.DrawRectangle(pen, 2, 2, w - 5, h - 5);
            string tag = sensors.CpuTemp >= sensors.GpuTemp
                ? string.Format(CultureInfo.InvariantCulture, "HIGH CPU {0:0}\u00b0C", sensors.CpuTemp)
                : string.Format(CultureInfo.InvariantCulture, "HIGH GPU {0:0}\u00b0C", sensors.GpuTemp);
            Rectangle pill = new Rectangle((w - 156) / 2, 8, 156, 22);
            using (var br = new SolidBrush(Color.FromArgb(215, alert)))
                g.FillRectangle(br, pill);
            DrawSmoothTextCentered(g, tag, GetFont("Bahnschrift SemiBold", 14f), Color.FromArgb(12, 16, 20), w * 0.5f, 11f);
        }

        public static Bitmap RenderFrame(int w, int h, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio, ScreenMode mode)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                activeIsMusicMode = (mode == ScreenMode.Music);
                Color accent = ResolveAdaptiveAccent(cfg, false);
                float uiAlpha = (mode == ScreenMode.PureWallpaper) ? 1.0f : ComputeUiOverlayAlpha(cfg, false);
                if (uiAlpha < 0.99f)
                {
                    g.Clear(DarkBase);
                    RenderBackground(g, w, h, cfg, accent, 0.90f, false);
                    Bitmap uiLayer = GetUiLayer(w, h);
                    skipBackgroundDraw = true;
                    try
                    {
                        using (var gu = Graphics.FromImage(uiLayer))
                        {
                            gu.Clear(Color.Transparent);
                            gu.SmoothingMode = SmoothingMode.AntiAlias;
                            gu.InterpolationMode = InterpolationMode.Bilinear;
                            gu.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                            gu.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            RenderSquareModeDispatch(gu, w, h, accent, cfg, sensors, media, audio, mode);
                        }
                    }
                    finally { skipBackgroundDraw = false; }
                    var cm = new ColorMatrix { Matrix33 = uiAlpha };
                    using (var attr = new ImageAttributes())
                    {
                        attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                        g.DrawImage(uiLayer, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attr);
                    }
                }
                else
                {
                    RenderSquareModeDispatch(g, w, h, accent, cfg, sensors, media, audio, mode);
                }

                DrawThermalAlertIfHot(g, w, h, cfg, sensors);

                if (cfg.Brightness < 100)
                {
                    int alpha = (int)((100 - cfg.Brightness) * 2.55f);
                    using (var dim = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                        g.FillRectangle(dim, 0, 0, w, h);
                }
            }
            return bmp;
        }

        // =====================================================================
        // NATIVE WIDE 1920x462 RENDERER (THERMALRIGHT TROFEO VISION 9.16)
        // =====================================================================
        public static Bitmap RenderWideFrame(int w, int h, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio, ScreenMode mode)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                activeIsMusicMode = (mode == ScreenMode.Music);
                Color accent = ResolveAdaptiveAccent(cfg, true);
                float uiAlpha = (mode == ScreenMode.PureWallpaper) ? 1.0f : ComputeUiOverlayAlpha(cfg, true);
                if (uiAlpha < 0.99f)
                {
                    g.Clear(DarkBase);
                    RenderBackground(g, w, h, cfg, accent, 0.72f, true);
                    Bitmap uiLayer = GetUiLayer(w, h);
                    skipBackgroundDraw = true;
                    try
                    {
                        using (var gu = Graphics.FromImage(uiLayer))
                        {
                            gu.Clear(Color.Transparent);
                            gu.SmoothingMode = SmoothingMode.AntiAlias;
                            gu.InterpolationMode = InterpolationMode.Bilinear;
                            gu.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                            gu.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            RenderWideModeDispatch(gu, w, h, accent, cfg, sensors, media, audio, mode);
                        }
                    }
                    finally { skipBackgroundDraw = false; }
                    var cm = new ColorMatrix { Matrix33 = uiAlpha };
                    using (var attr = new ImageAttributes())
                    {
                        attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                        g.DrawImage(uiLayer, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attr);
                    }
                }
                else
                {
                    RenderWideModeDispatch(g, w, h, accent, cfg, sensors, media, audio, mode);
                }

                if (cfg.Brightness < 100)
                {
                    int alpha = (int)((100 - cfg.Brightness) * 2.55f);
                    using (var dim = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                        g.FillRectangle(dim, 0, 0, w, h);
                }
            }
            return bmp;
        }

        // =====================================================================
        // SPLIT-MODE COMPLEMENTARY RENDERERS
        // =====================================================================
        static void RenderPureWallpaperScreen(Graphics g, int w, int h, Color cyan, Config cfg, bool isWide)
        {
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.95f, isWide);
        }

        static void RenderSquareClockOnly(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.88f, false);
            DrawOuterFrame(g, w, h, cyan);

            DateTime now = DateTime.Now;
            bool is12h = cfg.ClockFormat != "24h";
            string timeStr = is12h ? now.ToString("h:mm", CultureInfo.InvariantCulture) : now.ToString("HH:mm", CultureInfo.InvariantCulture);
            string ampm = is12h ? now.ToString("tt", CultureInfo.InvariantCulture).ToUpperInvariant() : "";
            string dateStr = now.ToString("dddd, dd MMM", CultureInfo.InvariantCulture).ToUpperInvariant();
            string wTemp, wCity, wCond;
            sensors.Weather.GetSnapshot(out wTemp, out wCity, out wCond);

            Rectangle card = new Rectangle(34, 118, w - 68, 244);
            DrawHudCard(g, card, 18, cyan, 140);
            DrawSmoothTextCentered(g, timeStr, GetFont("Bahnschrift SemiBold", 96f), IceWhite, w * 0.5f, 138f);
            if (!string.IsNullOrEmpty(ampm))
                DrawSmoothTextCentered(g, ampm, GetFont("Bahnschrift SemiBold", 24f), cyan, w * 0.5f, 238f);
            DrawSmoothTextCentered(g, dateStr, GetFont("Bahnschrift SemiBold", 22f), IceDim, w * 0.5f, 276f);
            DrawSmoothTextCentered(g, string.Format("{0}  ·  {1}", wTemp, Truncate(wCity, 14)), GetFont("Bahnschrift SemiBold", 20f), cyan, w * 0.5f, 314f);
        }

        static void RenderWideClockOnly(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.78f, true);
            DrawOuterFrame(g, w, h, cyan);

            DateTime now = DateTime.Now;
            bool is12h = cfg.ClockFormat != "24h";
            string timeStr = is12h ? now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant() : now.ToString("HH:mm", CultureInfo.InvariantCulture);
            string dateStr = now.ToString("dddd, dd MMMM yyyy", CultureInfo.InvariantCulture).ToUpperInvariant();
            string wTemp, wCity, wCond;
            sensors.Weather.GetSnapshot(out wTemp, out wCity, out wCond);

            Rectangle card = new Rectangle(380, 48, w - 760, h - 96);
            DrawHudCard(g, card, 20, cyan, 138);
            DrawSmoothTextCentered(g, timeStr, GetFont("Bahnschrift SemiBold", 148f), IceWhite, w * 0.5f, 76f);
            DrawSmoothTextCentered(g, dateStr, GetFont("Bahnschrift SemiBold", 34f), IceDim, w * 0.5f, 266f);
            DrawSmoothTextCentered(g, string.Format("{0}  ·  {1}  ·  {2}", wTemp, wCity, wCond), GetFont("Bahnschrift SemiBold", 28f), cyan, w * 0.5f, 326f);
        }

        static void RenderVitalsScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color ringTrack = Color.FromArgb(18, 52, 64);
            Color hotRed = Color.FromArgb(255, 64, 96);
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.88f, false);
            DrawOuterFrame(g, w, h, cyan);

            DrawHudCard(g, new Rectangle(14, 12, w - 28, 34), 8, cyan, 150);
            DrawSmoothText(g, "CORE VITALS", GetFont("Bahnschrift SemiBold", 17f), cyan, 26, 20);
            string clk = cfg.ClockFormat == "24h"
                ? DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)
                : DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant();
            DrawSmoothTextRight(g, clk, GetFont("Bahnschrift SemiBold", 17f), IceWhite, w - 26, 20);

            // Two large bold pump-block temp/load cards
            Rectangle cpuCard = new Rectangle(14, 56, 220, 322);
            Rectangle gpuCard = new Rectangle(246, 56, 220, 322);
            DrawHudCard(g, cpuCard, 14, cyan, 154);
            DrawHudCard(g, gpuCard, 14, cyan, 154);

            DrawSmoothTextCentered(g, "CPU", GetFont("Bahnschrift SemiBold", 22f), cyan, cpuCard.X + cpuCard.Width * 0.5f, 68f);
            DrawSmoothTextCentered(g, Truncate(sensors.CpuShortName, 14), GetFont("Bahnschrift", 14f), IceDim, cpuCard.X + cpuCard.Width * 0.5f, 96f);
            Color cpuArc = sensors.CpuTemp >= 80f ? hotRed : cyan;
            DrawArcGauge(g, new Rectangle(cpuCard.X + (cpuCard.Width - 148) / 2, 124, 148, 148), Math.Min(100f, sensors.CpuTemp > 0 ? sensors.CpuTemp : sensors.CpuLoad), cpuArc, ringTrack, 12f);
            string cpuMain = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.CpuTemp)
                : string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad);
            DrawSmoothTextCentered(g, cpuMain, GetFont("Bahnschrift SemiBold", 40f), IceWhite, cpuCard.X + cpuCard.Width * 0.5f, 174f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "LOAD {0:0}%", sensors.CpuLoad), GetFont("Bahnschrift SemiBold", 18f), IceWhite, cpuCard.X + cpuCard.Width * 0.5f, 294f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0.0}W  ·  {1:0.00} GHz", sensors.CpuPower, sensors.CpuGhz), GetFont("Bahnschrift", 15f), IceDim, cpuCard.X + cpuCard.Width * 0.5f, 324f);

            DrawSmoothTextCentered(g, "GPU", GetFont("Bahnschrift SemiBold", 22f), cyan, gpuCard.X + gpuCard.Width * 0.5f, 68f);
            DrawSmoothTextCentered(g, Truncate(sensors.GpuShortName, 14), GetFont("Bahnschrift", 14f), IceDim, gpuCard.X + gpuCard.Width * 0.5f, 96f);
            Color gpuArc = sensors.GpuTemp >= 80f ? hotRed : cyan;
            DrawArcGauge(g, new Rectangle(gpuCard.X + (gpuCard.Width - 148) / 2, 124, 148, 148), Math.Min(100f, sensors.GpuTemp), gpuArc, ringTrack, 12f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.GpuTemp), GetFont("Bahnschrift SemiBold", 40f), IceWhite, gpuCard.X + gpuCard.Width * 0.5f, 174f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "LOAD {0:0}%", sensors.GpuLoad), GetFont("Bahnschrift SemiBold", 18f), IceWhite, gpuCard.X + gpuCard.Width * 0.5f, 294f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}W  ·  {1:0} MHz", sensors.GpuPower, sensors.GpuClockMHz), GetFont("Bahnschrift", 15f), IceDim, gpuCard.X + gpuCard.Width * 0.5f, 324f);

            // Bottom RAM + Total Power strip
            Rectangle bot = new Rectangle(14, 388, w - 28, 78);
            DrawHudCard(g, bot, 12, cyan, 154);
            DrawSmoothText(g, "MEMORY", GetFont("Bahnschrift SemiBold", 16f), cyan, 28, 398);
            DrawSmoothTextRight(g, string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} GB ({2:0}%)", sensors.RamUsedGb, sensors.RamTotalGb, sensors.RamPercent),
                GetFont("Bahnschrift SemiBold", 16f), IceWhite, w - 28, 398);
            DrawProgressBar(g, new Rectangle(28, 428, w - 56, 12), sensors.RamPercent, ringTrack, Color.FromArgb(0, 155, 185), cyan, 6);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "TOTAL DRAW: {0:0} W", sensors.CpuPower + sensors.GpuPower),
                GetFont("Bahnschrift", 13f), IceDim, w * 0.5f, 444f);
        }

        static void RenderGamingThermalsScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color ringTrack = Color.FromArgb(18, 52, 64);
            Color hotRed = Color.FromArgb(255, 64, 96);
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.85f, false);
            DrawOuterFrame(g, w, h, cyan);

            DrawHudCard(g, new Rectangle(14, 12, w - 28, 34), 8, cyan, 156);
            DrawSmoothText(g, "\u25cf  THERMALS & POWER", GetFont("Bahnschrift SemiBold", 16f), cyan, 24, 20);
            DrawSmoothTextRight(g, Truncate(string.IsNullOrEmpty(sensors.GameTitle) ? "GAMING" : sensors.GameTitle, 14),
                GetFont("Bahnschrift SemiBold", 15f), IceWhite, w - 24, 21);

            Rectangle topCard = new Rectangle(14, 54, w - 28, 224);
            DrawHudCard(g, topCard, 14, cyan, 156);

            // Big side-by-side CPU & GPU thermal rings
            Color cpuCol = sensors.CpuTemp >= 80f ? hotRed : cyan;
            Color gpuCol = sensors.GpuTemp >= 80f ? hotRed : cyan;
            DrawArcGauge(g, new Rectangle(128 - 68, 152 - 68, 136, 136), Math.Min(100f, sensors.CpuTemp), cpuCol, ringTrack, 12f);
            DrawSmoothTextCentered(g, "CPU TEMP", GetFont("Bahnschrift SemiBold", 14f), cyan, 128f, 64f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.CpuTemp), GetFont("Bahnschrift SemiBold", 38f), IceWhite, 128f, 130f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}%  ·  {1:0}W", sensors.CpuLoad, sensors.CpuPower), GetFont("Bahnschrift SemiBold", 16f), IceDim, 128f, 236f);

            DrawArcGauge(g, new Rectangle(352 - 68, 152 - 68, 136, 136), Math.Min(100f, sensors.GpuTemp), gpuCol, ringTrack, 12f);
            DrawSmoothTextCentered(g, "GPU TEMP", GetFont("Bahnschrift SemiBold", 14f), cyan, 352f, 64f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.GpuTemp), GetFont("Bahnschrift SemiBold", 38f), IceWhite, 352f, 130f);
            DrawSmoothTextCentered(g, string.Format(CultureInfo.InvariantCulture, "{0:0}%  ·  {1:0}W", sensors.GpuLoad, sensors.GpuPower), GetFont("Bahnschrift SemiBold", 16f), IceDim, 352f, 236f);

            // Bottom Power / Load / Hotspot detail card
            Rectangle botCard = new Rectangle(14, 288, w - 28, 178);
            DrawHudCard(g, botCard, 14, cyan, 156);
            int y = 300;
            DrawSmoothText(g, "CPU LOAD", GetFont("Bahnschrift SemiBold", 15f), cyan, 28, y);
            DrawSmoothTextRight(g, string.Format(CultureInfo.InvariantCulture, "{0:0}%  ·  {1:0.00} GHz", sensors.CpuLoad, sensors.CpuGhz), GetFont("Bahnschrift SemiBold", 15f), IceWhite, w - 28, y);
            DrawProgressBar(g, new Rectangle(28, y + 22, w - 56, 10), sensors.CpuLoad, ringTrack, Color.FromArgb(0, 155, 185), cyan, 5);
            y += 46;
            DrawSmoothText(g, "GPU LOAD", GetFont("Bahnschrift SemiBold", 15f), cyan, 28, y);
            string gExtra = sensors.GpuHotspot > 0 ? string.Format(CultureInfo.InvariantCulture, "HS {0:0}\u00b0C", sensors.GpuHotspot) : string.Format(CultureInfo.InvariantCulture, "{0:0} MHz", sensors.GpuClockMHz);
            DrawSmoothTextRight(g, string.Format(CultureInfo.InvariantCulture, "{0:0}%  ·  {1}", sensors.GpuLoad, gExtra), GetFont("Bahnschrift SemiBold", 15f), IceWhite, w - 28, y);
            DrawProgressBar(g, new Rectangle(28, y + 22, w - 56, 10), sensors.GpuLoad, ringTrack, Color.FromArgb(0, 155, 185), cyan, 5);
            y += 46;
            DrawSmoothText(g, "SYSTEM POWER", GetFont("Bahnschrift SemiBold", 15f), cyan, 28, y);
            DrawSmoothTextRight(g, string.Format(CultureInfo.InvariantCulture, "{0:0} W  ·  RAM {1:0}%", sensors.CpuPower + sensors.GpuPower, sensors.RamPercent), GetFont("Bahnschrift SemiBold", 16f), IceWhite, w - 28, y);
            DrawProgressBar(g, new Rectangle(28, y + 22, w - 56, 10), Math.Min(100f, (sensors.CpuPower + sensors.GpuPower) / 3.2f), ringTrack, Color.FromArgb(0, 180, 150), cyan, 5);
        }

        static void RenderAlbumArtScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors, MediaReader media)
        {
            ClearCanvas(g);
            bool drawnArt = false;
            lock (media.CoverLock)
            {
                if (media.CoverArt != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    DrawCoverFill(g, media.CoverArt, new Rectangle(0, 0, w, h));
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    drawnArt = true;
                }
            }
            if (!drawnArt)
                RenderBackground(g, w, h, cfg, cyan, 0.90f, false);

            // Subtle rotating accent ring glow when playing
            double angle = (Environment.TickCount / 22.0) % 360.0;
            using (var sweepPen = new Pen(Color.FromArgb(140, cyan), 3f))
                g.DrawArc(sweepPen, 8, 8, w - 16, h - 16, (float)angle, 75f);
            DrawOuterFrame(g, w, h, cyan);

            // Sleek bottom glass bar with track + compact temps
            Rectangle bar = new Rectangle(12, h - 106, w - 24, 94);
            using (GraphicsPath gp = RoundedRect(bar, 12))
            {
                using (var br = new SolidBrush(Color.FromArgb(190, 4, 12, 18))) g.FillPath(br, gp);
                using (var pen = new Pen(Color.FromArgb(170, cyan), 1.4f)) g.DrawPath(pen, gp);
            }
            string title = string.IsNullOrWhiteSpace(media.Title) ? "No Media Playing" : media.Title;
            string artist = string.IsNullOrWhiteSpace(media.Artist) ? "NullHUD Music" : media.Artist;
            DrawMusicTextLine(g, title, 21f, FontStyle.Bold, DarkIceWhite, bar.X + 14, bar.Y + 10, bar.Width - 28, true);
            DrawMusicTextLine(g, artist, 15f, FontStyle.Regular, DarkIceDim, bar.X + 14, bar.Y + 40, bar.Width - 28, false);
            DrawSmoothText(g, string.Format(CultureInfo.InvariantCulture, "CPU {0:0}\u00b0C  ·  GPU {1:0}\u00b0C", sensors.CpuTemp, sensors.GpuTemp),
                GetFont("Bahnschrift SemiBold", 14f), cyan, bar.X + 14, bar.Y + 67);
            string clk = cfg.ClockFormat == "24h"
                ? DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)
                : DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant();
            DrawSmoothTextRight(g, clk, GetFont("Bahnschrift SemiBold", 14f), DarkIceDim, bar.Right - 14, bar.Y + 67);
        }

        static void RenderWideDashboard(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color ringTrack = Color.FromArgb(14, 52, 62);
            Color hotRed = Color.FromArgb(255, 64, 96);

            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.72f, true);
            DrawOuterFrame(g, w, h, cyan);

            DateTime now = DateTime.Now;
            bool is12h = cfg.ClockFormat != "24h";
            string timeStr = is12h
                ? now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant()
                : now.ToString("HH:mm", CultureInfo.InvariantCulture);
            string dateStr = now.ToString("ddd, dd MMM yyyy", CultureInfo.InvariantCulture).ToUpperInvariant();

            // CARD 1: SYSTEM CLOCK & LOCAL WEATHER
            Rectangle c1 = new Rectangle(14, 14, 462, 434);
            DrawHudCard(g, c1, 14, cyan, 178);
            DrawSmoothText(g, "SYSTEM CLOCK", GetFont("Bahnschrift SemiBold", 23f), cyan, c1.X + 18, c1.Y + 12);
            Font bigClock = GetFont("Bahnschrift SemiBold", 92f);
            DrawSmoothTextCentered(g, timeStr, bigClock, Color.FromArgb(55, cyan), c1.X + c1.Width * 0.5f + 2f, c1.Y + 52f);
            DrawSmoothTextCentered(g, timeStr, bigClock, IceWhite, c1.X + c1.Width * 0.5f, c1.Y + 50f);
            DrawSmoothTextCentered(g, dateStr, GetFont("Bahnschrift SemiBold", 30f), IceDim, c1.X + c1.Width * 0.5f, c1.Y + 180f);

            using (var divPen = new Pen(Color.FromArgb(85, cyan), 2f))
                g.DrawLine(divPen, c1.X + 18, c1.Y + 234, c1.Right - 18, c1.Y + 234);

            string wTemp, wCity, wCond;
            sensors.Weather.GetSnapshot(out wTemp, out wCity, out wCond);
            DrawSmoothText(g, "LOCAL WEATHER", GetFont("Bahnschrift SemiBold", 23f), cyan, c1.X + 18, c1.Y + 248);
            DrawSmoothText(g, wTemp, GetFont("Bahnschrift SemiBold", 76f), IceWhite, c1.X + 18, c1.Y + 294);
            DrawSmoothTextRight(g, Truncate(wCity, 12), GetFont("Bahnschrift SemiBold", 32f), IceWhite, c1.Right - 18, c1.Y + 302);
            if (!string.IsNullOrEmpty(wCond))
                DrawSmoothTextRight(g, Truncate(wCond, 16), GetFont("Bahnschrift SemiBold", 25f), IceDim, c1.Right - 18, c1.Y + 356);

            // CARD 2: CPU
            Rectangle c2 = new Rectangle(490, 14, 462, 434);
            string cpuCenter = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.CpuTemp)
                : string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad);
            string cpuPow = sensors.CpuPower > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0} W", sensors.CpuPower)
                : "--";
            DrawWideHardwareCard(g, c2, "CPU", sensors.CpuName.Replace("AMD ", ""),
                sensors.CpuLoad, cpuCenter,
                "LOAD", string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad),
                "POWER", cpuPow,
                "CLOCK", string.Format(CultureInfo.InvariantCulture, "{0:0.00} GHz", sensors.CpuGhz),
                "CPU THERMAL", sensors.CpuTemp > 0 ? sensors.CpuTemp : sensors.CpuLoad,
                sensors.CpuTemp > 0 ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.CpuTemp) : string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad),
                80f, cyan, ringTrack, hotRed);

            // CARD 3: GPU
            Rectangle c3 = new Rectangle(966, 14, 462, 434);
            string gpuSubLabel = sensors.GpuHotspot > 0 ? "HOTSPOT" : "CLOCK";
            string gpuSubVal = sensors.GpuHotspot > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.GpuHotspot)
                : (sensors.GpuClockMHz > 0 ? string.Format(CultureInfo.InvariantCulture, "{0:0} MHz", sensors.GpuClockMHz) : "--");
            DrawWideHardwareCard(g, c3, "GPU", sensors.GpuShortName,
                sensors.GpuLoad, string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.GpuTemp),
                "LOAD", string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.GpuLoad),
                "POWER", string.Format(CultureInfo.InvariantCulture, "{0:0} W", sensors.GpuPower),
                gpuSubLabel, gpuSubVal,
                "GPU THERMAL", sensors.GpuTemp,
                string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C", sensors.GpuTemp),
                82f, cyan, ringTrack, hotRed);

            // CARD 4A: MEMORY
            Rectangle c4a = new Rectangle(1442, 14, 464, 258);
            DrawHudCard(g, c4a, 14, cyan, 178);
            DrawSmoothText(g, "MEM", GetFont("Bahnschrift SemiBold", 34f), cyan, c4a.X + 16, c4a.Y + 8);
            string ramRatio = string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} GB", sensors.RamUsedGb, sensors.RamTotalGb);
            DrawSmoothTextRight(g, ramRatio, GetFont("Bahnschrift SemiBold", 27f), IceWhite, c4a.Right - 16, c4a.Y + 12);

            Rectangle memArc = new Rectangle(c4a.X + 18, c4a.Y + 56, 148, 148);
            DrawArcGauge(g, memArc, sensors.RamPercent, cyan, ringTrack, 16f);
            string memPctStr = string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.RamPercent);
            Font memPctFont = GetFont("Bahnschrift SemiBold", 44f);
            SizeF mSz = MeasureSmoothText(g, memPctStr, memPctFont);
            DrawSmoothText(g, memPctStr, memPctFont, IceWhite,
                memArc.X + memArc.Width * 0.5f - mSz.Width * 0.5f,
                memArc.Y + memArc.Height * 0.5f - mSz.Height * 0.5f + 2f);

            float freeGb = Math.Max(0f, sensors.RamTotalGb - sensors.RamUsedGb);
            DrawSmoothText(g, "IN USE", GetFont("Bahnschrift SemiBold", 19f), Color.FromArgb(0, 185, 205), c4a.X + 188, c4a.Y + 54);
            DrawSmoothText(g, string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", sensors.RamUsedGb), GetFont("Bahnschrift SemiBold", 39f), IceWhite, c4a.X + 188, c4a.Y + 76);
            DrawSmoothText(g, "FREE", GetFont("Bahnschrift SemiBold", 19f), Color.FromArgb(0, 185, 205), c4a.X + 188, c4a.Y + 132);
            DrawSmoothText(g, string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", freeGb), GetFont("Bahnschrift SemiBold", 39f), IceDim, c4a.X + 188, c4a.Y + 154);

            DrawProgressBar(g, new Rectangle(c4a.X + 16, c4a.Bottom - 36, c4a.Width - 32, 22), sensors.RamPercent,
                ringTrack, Color.FromArgb(0, 165, 195), cyan, 10);

            // CARD 4B: NETWORK + DISK I/O
            Rectangle cNet = new Rectangle(1442, 286, 225, 162);
            DrawHudCard(g, cNet, 14, cyan, 178);
            DrawSmoothText(g, "NETWORK", GetFont("Bahnschrift SemiBold", 23f), cyan, cNet.X + 14, cNet.Y + 10);
            string dnStr = sensors.NetDownKbps >= 1024f
                ? string.Format(CultureInfo.InvariantCulture, "\u2193 {0:0.0} M", sensors.NetDownKbps / 1024f)
                : string.Format(CultureInfo.InvariantCulture, "\u2193 {0:0} K", sensors.NetDownKbps);
            string upStr = sensors.NetUpKbps >= 1024f
                ? string.Format(CultureInfo.InvariantCulture, "\u2191 {0:0.0} M", sensors.NetUpKbps / 1024f)
                : string.Format(CultureInfo.InvariantCulture, "\u2191 {0:0} K", sensors.NetUpKbps);
            DrawSmoothText(g, dnStr, GetFont("Bahnschrift SemiBold", 36f), IceWhite, cNet.X + 14, cNet.Y + 48);
            DrawSmoothText(g, upStr, GetFont("Bahnschrift SemiBold", 36f), IceDim, cNet.X + 14, cNet.Y + 102);

            Rectangle cDisk = new Rectangle(1681, 286, 225, 162);
            DrawHudCard(g, cDisk, 14, cyan, 178);
            DrawSmoothText(g, "DISK I/O", GetFont("Bahnschrift SemiBold", 23f), cyan, cDisk.X + 14, cDisk.Y + 10);
            DrawSmoothText(g, string.Format(CultureInfo.InvariantCulture, "R {0:0.0} M", sensors.DiskReadMbps),
                GetFont("Bahnschrift SemiBold", 36f), IceWhite, cDisk.X + 14, cDisk.Y + 48);
            DrawSmoothText(g, string.Format(CultureInfo.InvariantCulture, "W {0:0.0} M", sensors.DiskWriteMbps),
                GetFont("Bahnschrift SemiBold", 36f), IceDim, cDisk.X + 14, cDisk.Y + 102);
        }

        static void DrawWideHardwareCard(Graphics g, Rectangle card, string title, string model,
            float ringPct, string centerText,
            string lbl1, string val1, string lbl2, string val2, string lbl3, string val3,
            string barLabel, float thermalVal, string barValText, float hotThreshold,
            Color cyan, Color ringTrack, Color hotRed)
        {
            DrawHudCard(g, card, 14, cyan, 178);
            DrawSmoothText(g, title, GetFont("Bahnschrift SemiBold", 36f), cyan, card.X + 16, card.Y + 8);
            DrawSmoothTextRight(g, Truncate(model, 13), GetFont("Bahnschrift SemiBold", 25f), IceDim, card.Right - 16, card.Y + 16);

            Color activeAccent = thermalVal >= hotThreshold ? hotRed : cyan;
            Rectangle arcRect = new Rectangle(card.X + 16, card.Y + 70, 210, 210);
            DrawArcGauge(g, arcRect, ringPct, activeAccent, ringTrack, 20f);

            Font centerFont = GetFont("Bahnschrift SemiBold", centerText.Length <= 4 ? 54f : 42f);
            SizeF cSz = MeasureSmoothText(g, centerText, centerFont);
            DrawSmoothText(g, centerText, centerFont, IceWhite,
                arcRect.X + arcRect.Width * 0.5f - cSz.Width * 0.5f,
                arcRect.Y + arcRect.Height * 0.5f - cSz.Height * 0.5f + 2f);

            int rx = card.X + 240;
            Color subLbl = Color.FromArgb(0, 185, 205);
            DrawSmoothText(g, lbl1, GetFont("Bahnschrift SemiBold", 19f), subLbl, rx, card.Y + 60);
            DrawSmoothText(g, val1, GetFont("Bahnschrift SemiBold", 43f), IceWhite, rx, card.Y + 80);
            DrawSmoothText(g, lbl2, GetFont("Bahnschrift SemiBold", 19f), subLbl, rx, card.Y + 142);
            DrawSmoothText(g, val2, GetFont("Bahnschrift SemiBold", 43f), IceWhite, rx, card.Y + 162);
            DrawSmoothText(g, lbl3, GetFont("Bahnschrift SemiBold", 19f), subLbl, rx, card.Y + 224);
            DrawSmoothText(g, val3, GetFont("Bahnschrift SemiBold", 33f), IceDim, rx, card.Y + 244);

            DrawSmoothText(g, barLabel, GetFont("Bahnschrift SemiBold", 23f), cyan, card.X + 16, card.Y + 324);
            DrawSmoothTextRight(g, barValText, GetFont("Bahnschrift SemiBold", 32f), IceWhite, card.Right - 16, card.Y + 316);

            float thermalPct = Math.Max(0f, Math.Min(100f, ((thermalVal - 25f) / 70f) * 100f));
            DrawProgressBar(g, new Rectangle(card.X + 16, card.Y + 368, card.Width - 32, 32), thermalPct,
                ringTrack, Color.FromArgb(0, 165, 195), activeAccent, 13);
        }

        static void DrawArcGauge(Graphics g, Rectangle arcRect, float pct, Color accent, Color track, float thickness)
        {
            using (var trkPen = new Pen(track, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(trkPen, arcRect, 135f, 270f);
            float sweep = Math.Max(4f, Math.Min(270f, (Math.Max(0f, Math.Min(100f, pct)) / 100f) * 270f));
            using (var glowPen = new Pen(Color.FromArgb(55, accent), thickness + 5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(glowPen, arcRect, 135f, sweep);
            using (var valPen = new Pen(accent, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(valPen, arcRect, 135f, sweep);
        }

        static void DrawCoverFill(Graphics g, Image img, Rectangle dest)
        {
            if (img == null || img.Width <= 0 || img.Height <= 0) return;
            float srcAspect = (float)img.Width / img.Height;
            float dstAspect = (float)dest.Width / dest.Height;
            RectangleF srcRect;
            if (srcAspect > dstAspect)
            {
                float cropW = img.Height * dstAspect;
                srcRect = new RectangleF((img.Width - cropW) * 0.5f, 0f, cropW, img.Height);
            }
            else
            {
                float cropH = img.Width / dstAspect;
                srcRect = new RectangleF(0f, (img.Height - cropH) * 0.5f, img.Width, cropH);
            }
            g.DrawImage(img, dest, srcRect, GraphicsUnit.Pixel);
        }

        static void RenderWideMusic(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio)
        {
            Color trackBg = Color.FromArgb(16, 48, 60);
            ClearCanvas(g);

            bool customWp = cfg != null && !string.Equals(cfg.GetEffectiveWallpaper(true, true), "matrix", StringComparison.OrdinalIgnoreCase);
            if (!customWp)
            {
                lock (media.CoverLock)
                {
                    if (media.BlurredBg != null)
                    {
                        g.DrawImage(media.BlurredBg, 0, 0, w, h);
                        using (var ov = new SolidBrush(Color.FromArgb(204, 3, 10, 16)))
                            g.FillRectangle(ov, 0, 0, w, h);
                    }
                }
            }
            RenderBackground(g, w, h, cfg, cyan, customWp ? 0.80f : 0.55f, true);
            DrawOuterFrame(g, w, h, cyan);

            bool splitNoArt = cfg != null && cfg.IsSplitMode;

            // 1. Left Album Cover (Duplicate mode only — Split mode shows full-bleed art on Lovingcool)
            if (!splitNoArt)
            {
                Rectangle artRect = new Rectangle(30, 36, 390, 390);
                using (GraphicsPath clipPath = RoundedRect(artRect, 18))
                {
                    GraphicsState st = g.Save();
                    g.SetClip(clipPath);
                    Bitmap art = null;
                    lock (media.CoverLock) { art = media.CoverArt; }
                    if (art != null)
                    {
                        lock (media.CoverLock)
                        {
                            if (media.CoverArt != null) DrawCoverFill(g, media.CoverArt, artRect);
                        }
                    }
                    else
                    {
                        using (var bg = new SolidBrush(Color.FromArgb(8, 28, 38))) g.FillRectangle(bg, artRect);
                        int cx = artRect.X + artRect.Width / 2;
                        int cy = artRect.Y + artRect.Height / 2;
                        using (var discBr = new SolidBrush(Color.FromArgb(20, 26, 30))) g.FillEllipse(discBr, cx - 150, cy - 150, 300, 300);
                        using (var grvPen = new Pen(Color.FromArgb(55, cyan), 1.8f))
                        {
                            g.DrawEllipse(grvPen, cx - 130, cy - 130, 260, 260);
                            g.DrawEllipse(grvPen, cx - 100, cy - 100, 200, 200);
                            g.DrawEllipse(grvPen, cx - 70, cy - 70, 140, 140);
                        }
                        using (var lblBr = new SolidBrush(cyan)) g.FillEllipse(lblBr, cx - 46, cy - 46, 92, 92);
                        using (var holeBr = new SolidBrush(Color.Black)) g.FillEllipse(holeBr, cx - 10, cy - 10, 20, 20);
                    }
                    g.Restore(st);

                    using (var glowPen = new Pen(Color.FromArgb(75, cyan), 10f)) g.DrawPath(glowPen, clipPath);
                    using (var borderPen = new Pen(cyan, 4.5f)) g.DrawPath(borderPen, clipPath);
                }
            }

            // 2. Track Info + Progress Bar
            int tx = splitNoArt ? 34 : 456;
            int maxTw = splitNoArt ? 758 : 796;
            string title = string.IsNullOrEmpty(media.Title) ? "No Track Playing" : media.Title;
            string artist = string.IsNullOrEmpty(media.Artist) ? "Unknown Artist" : media.Artist;
            string album = media.Album ?? "";

            if (title != lastMarqueeTitle)
            {
                lastMarqueeTitle = title;
                marqueeStart = DateTime.UtcNow;
            }

            DrawSmoothText(g, media.IsPlaying ? "\u25cf  NOW PLAYING" : "\u25cb  PAUSED", GetFont("Bahnschrift SemiBold", 28f), cyan, tx, 34f);
            DrawWideMusicText(g, title, 74f, FontStyle.Bold, IceWhite, tx, 82, maxTw);
            DrawWideMusicText(g, artist, 46f, FontStyle.Bold, cyan, tx, 174, maxTw);
            if (!string.IsNullOrEmpty(album) && !string.Equals(album, title, StringComparison.OrdinalIgnoreCase))
                DrawWideMusicText(g, album, 30f, FontStyle.Regular, IceDim, tx, 236, maxTw);

            int barY = 298, barH = 16;
            double prog = media.Duration.TotalSeconds > 0.5
                ? Math.Max(0.0, Math.Min(1.0, media.Position.TotalSeconds / media.Duration.TotalSeconds))
                : 0.0;
            DrawProgressBar(g, new Rectangle(tx, barY, maxTw, barH), (float)(prog * 100.0),
                trackBg, Color.FromArgb(0, 180, 210), cyan, 8);

            int fillW = (int)Math.Round(maxTw * prog);
            int knobX = tx + fillW;
            int knobY = barY + barH / 2;
            using (var glowBr = new SolidBrush(Color.FromArgb(85, cyan))) g.FillEllipse(glowBr, knobX - 18, knobY - 18, 36, 36);
            using (var knobBr = new SolidBrush(IceWhite)) g.FillEllipse(knobBr, knobX - 10, knobY - 10, 20, 20);

            Font timeFont = GetFont("Bahnschrift SemiBold", 32f);
            DrawSmoothText(g, FormatTime(media.Position), timeFont, IceWhite, tx, barY + 24f);
            DrawSmoothTextRight(g, FormatTime(media.Duration), timeFont, IceWhite, tx + maxTw, barY + 24f);

            string statsLine = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "CPU {0:0}% {1:0}\u00b0C   \u00b7   GPU {2:0}% {3:0}\u00b0C   \u00b7   RAM {4:0.0} GB",
                    sensors.CpuLoad, sensors.CpuTemp, sensors.GpuLoad, sensors.GpuTemp, sensors.RamUsedGb)
                : string.Format(CultureInfo.InvariantCulture, "CPU {0:0}%   \u00b7   GPU {1:0}% {2:0}\u00b0C   \u00b7   RAM {3:0.0}/{4:0} GB",
                    sensors.CpuLoad, sensors.GpuLoad, sensors.GpuTemp, sensors.RamUsedGb, sensors.RamTotalGb);
            DrawSmoothText(g, statsLine, GetFont("Bahnschrift SemiBold", 25f), IceDim, tx, 384f);

            // 3. Right Live CAVA Music Visualizer (expanded 64-bar panoramic in Split mode, 42-bar in Duplicate mode)
            Rectangle specCard = splitNoArt ? new Rectangle(822, 34, 1068, 394) : new Rectangle(1284, 34, 606, 394);
            DrawHudCard(g, specCard, 16, cyan, 155);

            float sx = specCard.X + 18f, sy = specCard.Y + 18f, sw = specCard.Width - 36f, sh = specCard.Height - 36f;
            int nBars = Math.Min(splitNoArt ? 64 : 42, audio.NumBars);
            float pitch = sw / Math.Max(1, nBars);
            float bw = Math.Max(5f, pitch - 3.5f);

            using (var barGrad = new LinearGradientBrush(new RectangleF(sx, sy, sw, sh), IceWhite, Color.FromArgb(0, 125, 148), 90f))
            using (var peakBr = new SolidBrush(IceWhite))
            {
                barGrad.InterpolationColors = new ColorBlend(3)
                {
                    Colors = new[] { Color.FromArgb(165, 255, 255), cyan, Color.FromArgb(0, 110, 130) },
                    Positions = new[] { 0.0f, 0.25f, 1.0f }
                };

                for (int i = 0; i < nBars; i++)
                {
                    int srcIdx = (int)((i / (float)nBars) * audio.NumBars);
                    float val = audio.Bars[srcIdx];
                    float pk = Math.Max(val, audio.Peaks[srcIdx]);
                    float bx = sx + i * pitch;
                    float bh = Math.Max(4f, val * (sh - 12f));
                    float by = sy + sh - bh;
                    g.FillRectangle(barGrad, bx, by, bw, bh);

                    if (pk > 0.02f)
                    {
                        float pkh = Math.Max(4f, pk * (sh - 12f));
                        float pky = Math.Max(sy, sy + sh - pkh - 5f);
                        g.FillRectangle(peakBr, bx, pky, bw, 4f);
                    }
                }
            }
        }

        static void DrawWideMusicText(Graphics g, string text, float pxSize, FontStyle style, Color color, int x, int y, int maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (TextScriptHelper.HasNonLatinScript(text))
            {
                string family = TextScriptHelper.ContainsKhmer(text) ? "Khmer UI" : "Segoe UI";
                using (var uf = new Font(family, pxSize, style, GraphicsUnit.Pixel))
                {
                    int h = (int)Math.Ceiling(pxSize * 1.65f);
                    TextFormatFlags tff = TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                    TextRenderer.DrawText(g, text, uf, new Rectangle(x, y, maxWidth, h), color, tff);
                }
                return;
            }
            string latFamily = style == FontStyle.Bold ? "Bahnschrift SemiBold" : "Bahnschrift";
            DrawSmoothMarquee(g, text, GetFont(latFamily, pxSize * 0.85f), color, x, y, maxWidth);
        }

        static void RenderWideGaming(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color barTrack = Color.FromArgb(14, 48, 58);
            Color cyanDim = Color.FromArgb(0, 175, 195);
            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.72f, true);
            DrawOuterFrame(g, w, h, cyan);

            // LEFT HERO CARD: GAME TITLE + LIVE FPS / GPU TELEMETRY CHART
            Rectangle heroCard = new Rectangle(16, 16, 1024, 430);
            DrawHudCard(g, heroCard, 14, cyan, 175);

            string title = string.IsNullOrEmpty(sensors.GameTitle) ? "ACTIVE GAME" : sensors.GameTitle;
            if (TextScriptHelper.HasNonLatinScript(title))
                DrawWideMusicText(g, "\u25cf  " + Truncate(title, 22), 36f, FontStyle.Bold, cyan, heroCard.X + 22, heroCard.Y + 10, heroCard.Width - 220);
            else
                DrawSmoothText(g, "\u25cf  " + Truncate(title, 22), GetFont("Bahnschrift SemiBold", 36f), cyan, heroCard.X + 22, heroCard.Y + 12);
            TimeSpan elapsed = DateTime.UtcNow - sensors.GameStartTime;
            if (elapsed.TotalSeconds < 0) elapsed = TimeSpan.Zero;
            string dur = string.Format("{0:00}:{1:00}:{2:00}", (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);
            DrawSmoothTextRight(g, dur, GetFont("Bahnschrift SemiBold", 30f), IceDim, heroCard.Right - 22, heroCard.Y + 16);

            int fpsVal = (int)Math.Round(sensors.GameFps);
            bool hasFps = fpsVal > 0;
            string heroNum = hasFps ? fpsVal.ToString(CultureInfo.InvariantCulture) : "--";
            string heroUnit = "FPS";

            Font giantFont = GetFont("Bahnschrift SemiBold", 112f);
            DrawSmoothText(g, heroNum, giantFont, Color.FromArgb(55, cyan), heroCard.X + 26, heroCard.Y + 54);
            DrawSmoothText(g, heroNum, giantFont, IceWhite, heroCard.X + 24, heroCard.Y + 52);
            SizeF heroSz = MeasureSmoothText(g, heroNum, giantFont);
            DrawSmoothText(g, heroUnit, GetFont("Bahnschrift SemiBold", 36f), cyan, heroCard.X + 34 + heroSz.Width, heroCard.Y + 96);
            string msStr = hasFps ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} ms", 1000.0 / fpsVal) : "-- ms";
            DrawSmoothText(g, msStr, GetFont("Bahnschrift", 24f), IceDim, heroCard.X + 34 + heroSz.Width, heroCard.Y + 144);

            // Right side of top hero: AVG / MIN / MAX FPS
            int minV = 9999, maxV = 0, sumV = 0, cntV = 0;
            float[] hist = sensors.GetFpsHistorySnapshot();
            foreach (float f in hist)
            {
                int iv = (int)Math.Round(f);
                if (iv > 0) { if (iv < minV) minV = iv; if (iv > maxV) maxV = iv; sumV += iv; cntV++; }
            }
            if (cntV == 0 && hasFps) { minV = maxV = sumV = fpsVal; cntV = 1; }
            int avgV = cntV > 0 ? sumV / cntV : 0;
            int statX = heroCard.Right - 410;
            DrawSmoothText(g, "AVG", GetFont("Bahnschrift SemiBold", 22f), cyanDim, statX, heroCard.Y + 64);
            DrawSmoothText(g, cntV > 0 ? avgV.ToString() : "--", GetFont("Bahnschrift SemiBold", 52f), IceWhite, statX, heroCard.Y + 92);
            DrawSmoothText(g, "MIN", GetFont("Bahnschrift SemiBold", 22f), cyanDim, statX + 135, heroCard.Y + 64);
            DrawSmoothText(g, cntV > 0 ? minV.ToString() : "--", GetFont("Bahnschrift SemiBold", 52f), IceWhite, statX + 135, heroCard.Y + 92);
            DrawSmoothText(g, "MAX", GetFont("Bahnschrift SemiBold", 22f), cyanDim, statX + 270, heroCard.Y + 64);
            DrawSmoothText(g, cntV > 0 ? maxV.ToString() : "--", GetFont("Bahnschrift SemiBold", 52f), IceWhite, statX + 270, heroCard.Y + 92);

            // Live 60s FPS Telemetry Graph
            int gx = heroCard.X + 24, gy = heroCard.Y + 202, gw = heroCard.Width - 48, gh = 186;
            using (var gridPen = new Pen(Color.FromArgb(45, cyan), 1.2f))
            {
                for (int r = 0; r <= 4; r++)
                {
                    int ly = gy + (int)(gh * r / 4.0);
                    g.DrawLine(gridPen, gx, ly, gx + gw, ly);
                }
            }
            float graphMax = Math.Max(144f, maxV * 1.15f);
            DrawSparklineRange(g, gx, gy, gw, gh, hist, 0f, graphMax, cyan, 75);
            DrawSmoothText(g, "LIVE FPS HISTORY (60S)",
                GetFont("Bahnschrift SemiBold", 19f), cyanDim, gx + 4, gy + gh + 6);

            // RIGHT STACK: 3 WIDE HARDWARE TELEMETRY CARDS
            int rx = 1056, rw = 848;
            string gpuSub = sensors.GpuHotspot > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C   HOT {1:0}\u00b0C   {2:0} W", sensors.GpuTemp, sensors.GpuHotspot, sensors.GpuPower)
                : string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C   {1:0} MHz   {2:0} W", sensors.GpuTemp, sensors.GpuClockMHz, sensors.GpuPower);
            DrawWideTelemetryCard(g, new Rectangle(rx, 16, rw, 134), "GPU  ·  " + sensors.GpuShortName,
                string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.GpuLoad), sensors.GpuLoad, gpuSub, cyan, barTrack);

            string cpuSub = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00b0C   {1:0} W   {2:0.00} GHz", sensors.CpuTemp, sensors.CpuPower, sensors.CpuGhz)
                : string.Format(CultureInfo.InvariantCulture, "{0:0.00} GHz", sensors.CpuGhz);
            DrawWideTelemetryCard(g, new Rectangle(rx, 164, rw, 134), "CPU  ·  " + sensors.CpuShortName,
                string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad), sensors.CpuLoad, cpuSub, cyan, barTrack);

            float freeGb = Math.Max(0f, sensors.RamTotalGb - sensors.RamUsedGb);
            DrawWideTelemetryCard(g, new Rectangle(rx, 312, rw, 134), "MEMORY",
                string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.RamPercent), sensors.RamPercent,
                string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} GB   (FREE {2:0.0} GB)", sensors.RamUsedGb, sensors.RamTotalGb, freeGb),
                cyan, barTrack);
        }

        static void DrawWideTelemetryCard(Graphics g, Rectangle rect, string label, string pctText, float pctVal, string detail, Color cyan, Color barTrack)
        {
            DrawHudCard(g, rect, 14, cyan, 178);
            DrawSmoothText(g, label, GetFont("Bahnschrift SemiBold", 34f), cyan, rect.X + 20, rect.Y + 6);
            DrawSmoothTextRight(g, pctText, GetFont("Bahnschrift SemiBold", 52f), IceWhite, rect.Right - 20, rect.Y + 2);
            DrawSmoothText(g, detail, GetFont("Bahnschrift SemiBold", 29f), IceDim, rect.X + 20, rect.Y + 54);
            DrawProgressBar(g, new Rectangle(rect.X + 20, rect.Bottom - 36, rect.Width - 40, 24), pctVal,
                barTrack, Color.FromArgb(0, 165, 195), cyan, 10);
        }

        static void DrawOuterFrame(Graphics g, int w, int h, Color cyan)
        {
            using (var glowPen = new Pen(Color.FromArgb(35, cyan), 4f))
                g.DrawRectangle(glowPen, 4, 4, w - 8, h - 8);
            using (var borderPen = new Pen(Color.FromArgb(168, cyan), 1.5f))
                g.DrawRectangle(borderPen, 6, 6, w - 12, h - 12);
        }

        // ---------------------------------------------------------------------
        // MODE 3: #00FFFF + #E6FFFF CYAN GAMING TELEMETRY SCREEN
        // ---------------------------------------------------------------------
        static void RenderGamingScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color cyanDim = Color.FromArgb(0, 175, 195);
            Color barTrack = Color.FromArgb(14, 52, 62);

            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.85f, false);
            DrawOuterFrame(g, w, h, cyan);

            // 1. Top Header Glass Strip (Game Name, Clock)
            DrawHudCard(g, new Rectangle(16, 10, 448, 32), 8, cyan, 158);
            string gameName = string.IsNullOrEmpty(sensors.GameTitle) ? "Active Game" : sensors.GameTitle;
            string clockStr = cfg.ClockFormat == "24h"
                ? DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)
                : DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant();

            Font clkFont = GetFont("Bahnschrift SemiBold", 15f);
            Font titleFont = GetFont("Bahnschrift SemiBold", 20f);
            int cw = (int)Math.Ceiling(MeasureSmoothText(g, clockStr, clkFont).Width);
            DrawSmoothTextRight(g, clockStr, clkFont, cyan, w - 26, 17f);
            DrawSmoothMarquee(g, gameName, titleFont, IceWhite, 26, 14, w - 62 - cw);

            // 2. Hero FPS & 60s Telemetry Curve Card (y=48..242)
            Rectangle heroCard = new Rectangle(16, 48, 448, 194);
            DrawHudCard(g, heroCard, 12, cyan, 158);

            int gx = 26, gy = 122, gw = 320, gh = 110;
            using (var guidePen = new Pen(Color.FromArgb(26, cyan), 1f))
            {
                g.DrawLine(guidePen, gx, gy + gh / 3, gx + gw, gy + gh / 3);
                g.DrawLine(guidePen, gx, gy + (gh * 2) / 3, gx + gw, gy + (gh * 2) / 3);
            }
            float[] fpsHist = sensors.GetFpsHistorySnapshot();
            DrawSparklineRange(g, gx, gy, gw, gh, fpsHist, 0f, 210f, cyan, 65);

            Font axisFont = GetFont("Bahnschrift", 12f);
            DrawSmoothText(g, "-60s", axisFont, cyanDim, gx, gy + gh - 15);
            DrawSmoothTextRight(g, "NOW", axisFont, cyanDim, gx + gw, gy + gh - 15);

            // Hero FPS counter (#E6FFFF with subtle cyan aura)
            int fpsVal = (int)Math.Round(sensors.GameFps);
            string fpsStr = fpsVal > 0 ? fpsVal.ToString(CultureInfo.InvariantCulture) : "--";
            Font fpsFont = GetFont("Bahnschrift SemiBold", 54f);
            DrawSmoothText(g, fpsStr, fpsFont, Color.FromArgb(45, cyan), 28f, 55f);
            DrawSmoothText(g, fpsStr, fpsFont, IceWhite, 26f, 53f);

            int fpsW = (int)Math.Ceiling(MeasureSmoothText(g, fpsStr, fpsFont).Width);
            DrawSmoothText(g, "FPS", GetFont("Bahnschrift SemiBold", 20f), cyan, 34f + fpsW, 61f);
            string msStr = fpsVal > 0 ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} ms", 1000f / fpsVal) : "-- ms";
            DrawSmoothText(g, msStr, GetFont("Bahnschrift", 14f), IceDim, 34f + fpsW, 86f);

            using (var sepPen = new Pen(Color.FromArgb(55, cyan), 1f))
                g.DrawLine(sepPen, 358, 58, 358, 232);

            int minFps = int.MaxValue, maxFps = 0, sumFps = 0, cntFps = 0;
            foreach (float f in fpsHist)
            {
                if (f > 1f)
                {
                    int iv = (int)Math.Round(f);
                    if (iv < minFps) minFps = iv;
                    if (iv > maxFps) maxFps = iv;
                    sumFps += iv;
                    cntFps++;
                }
            }
            if (cntFps == 0 && fpsVal > 0) { minFps = maxFps = sumFps = fpsVal; cntFps = 1; }
            int avgFps = cntFps > 0 ? (sumFps / cntFps) : 0;

            Font statValFont = GetFont("Bahnschrift SemiBold", 22f);
            int sx = 372;
            DrawSmoothText(g, "AVG", axisFont, cyanDim, sx, 56f);
            DrawSmoothText(g, avgFps > 0 ? avgFps.ToString(CultureInfo.InvariantCulture) : "--", statValFont, IceWhite, sx, 71f);

            DrawSmoothText(g, "MIN", axisFont, cyanDim, sx, 114f);
            DrawSmoothText(g, cntFps > 0 ? minFps.ToString(CultureInfo.InvariantCulture) : "--", statValFont, IceWhite, sx, 129f);

            DrawSmoothText(g, "MAX", axisFont, cyanDim, sx, 172f);
            DrawSmoothText(g, cntFps > 0 ? maxFps.ToString(CultureInfo.InvariantCulture) : "--", statValFont, IceWhite, sx, 187f);

            // 3. Bottom Hardware Telemetry Rows (GPU, CPU, MEM)
            string gpuDetail = sensors.GpuHotspot > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}°C   HOT {1:0}°C   {2:0} W", sensors.GpuTemp, sensors.GpuHotspot, sensors.GpuPower)
                : (sensors.GpuClockMHz > 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0}°C   {1:0} MHz   {2:0} W", sensors.GpuTemp, sensors.GpuClockMHz, sensors.GpuPower)
                    : string.Format(CultureInfo.InvariantCulture, "{0:0}°C   {1:0} W", sensors.GpuTemp, sensors.GpuPower));
            DrawTelemetryRow(g, new Rectangle(16, 250, 448, 66),
                "GPU", string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.GpuLoad), sensors.GpuLoad,
                gpuDetail,
                cyan, barTrack);

            string cpuDetails = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}°C   {1:0} W   {2:0.00} GHz", sensors.CpuTemp, sensors.CpuPower, sensors.CpuGhz)
                : string.Format(CultureInfo.InvariantCulture, "Ryzen 5 5600   {0:0.00} GHz", sensors.CpuGhz);

            DrawTelemetryRow(g, new Rectangle(16, 324, 448, 66),
                "CPU", string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad), sensors.CpuLoad,
                cpuDetails, cyan, barTrack);

            float freeGb = Math.Max(0f, sensors.RamTotalGb - sensors.RamUsedGb);
            DrawTelemetryRow(g, new Rectangle(16, 398, 448, 66),
                "MEM", string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.RamPercent), sensors.RamPercent,
                string.Format(CultureInfo.InvariantCulture, "USED {0:0.0} GB   FREE {1:0.0} GB", sensors.RamUsedGb, freeGb),
                cyan, barTrack);
        }

        static void DrawTelemetryRow(Graphics g, Rectangle row, string label, string bigRight, float percent, string details,
            Color cyan, Color barTrack)
        {
            DrawHudCard(g, row, 10, cyan, 158);
            DrawSmoothText(g, label, GetFont("Bahnschrift SemiBold", 20f), cyan, row.X + 14, row.Y + 6);
            DrawSmoothTextRight(g, bigRight, GetFont("Bahnschrift SemiBold", 22f), IceWhite, row.Right - 14, row.Y + 5);

            DrawProgressBar(g, new Rectangle(row.X + 14, row.Y + 32, row.Width - 28, 7), percent,
                barTrack, Color.FromArgb(0, 175, 200), cyan, 3);

            DrawSmoothText(g, details, GetFont("Bahnschrift", 13f), IceDim, row.X + 14, row.Y + 43);
        }

        // ---------------------------------------------------------------------
        // MODE 1: NOW-PLAYING MUSIC + MATRIX RAIN + CAVA PEAKS VISUALIZER
        // ---------------------------------------------------------------------
        static void RenderMusicScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors, MediaReader media, WasapiCava audio)
        {
            Color trackBg = Color.FromArgb(14, 52, 60);

            ClearCanvas(g);

            bool customWp = cfg != null && !string.Equals(cfg.GetEffectiveWallpaper(true, true), "matrix", StringComparison.OrdinalIgnoreCase);
            if (!customWp)
            {
                // Softly tint blurred album art beneath the bright Matrix rain
                lock (media.CoverLock)
                {
                    if (media.BlurredBg != null)
                    {
                        var cm = new ColorMatrix { Matrix33 = 0.34f };
                        using (var attr = new ImageAttributes())
                        {
                            attr.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                            g.DrawImage(media.BlurredBg, new Rectangle(0, 0, w, h),
                                0, 0, media.BlurredBg.Width, media.BlurredBg.Height, GraphicsUnit.Pixel, attr);
                        }
                    }
                }
            }

            RenderBackground(g, w, h, cfg, cyan, customWp ? 0.85f : 0.94f, false);
            DrawOuterFrame(g, w, h, cyan);

            // Top-left cover art card
            Rectangle artRect = new Rectangle(16, 16, 148, 148);
            for (int glow = 8; glow >= 2; glow -= 2)
            {
                Rectangle gr = Rectangle.Inflate(artRect, glow, glow);
                using (GraphicsPath gp = RoundedRect(gr, 14 + glow / 2))
                using (var pen = new Pen(Color.FromArgb(26 - glow * 2, cyan), 3f))
                    g.DrawPath(pen, gp);
            }

            using (GraphicsPath clipPath = RoundedRect(artRect, 14))
            {
                GraphicsState state = g.Save();
                g.SetClip(clipPath);
                bool drewCover = false;
                lock (media.CoverLock)
                {
                    if (media.CoverArt != null)
                    {
                        DrawCoverFill(g, media.CoverArt, artRect);
                        drewCover = true;
                    }
                }
                if (!drewCover)
                {
                    using (var cardBg = new LinearGradientBrush(artRect, Color.FromArgb(8, 95, 102), Color.FromArgb(4, 38, 42), 135f))
                        g.FillRectangle(cardBg, artRect);
                    int cx = artRect.X + artRect.Width / 2;
                    int cy = artRect.Y + artRect.Height / 2;
                    using (var vinylBr = new SolidBrush(Color.FromArgb(20, 24, 26)))
                        g.FillEllipse(vinylBr, cx - 56, cy - 56, 112, 112);
                    using (var groovePen = new Pen(Color.FromArgb(34, 42, 46), 1f))
                    {
                        for (int r = 24; r <= 50; r += 5)
                            g.DrawEllipse(groovePen, cx - r, cy - r, r * 2, r * 2);
                    }
                    using (var lblBr = new SolidBrush(cyan))
                        g.FillEllipse(lblBr, cx - 18, cy - 18, 36, 36);
                    using (var holeBr = new SolidBrush(Color.Black))
                        g.FillEllipse(holeBr, cx - 4, cy - 4, 8, 8);
                }
                g.Restore(state);

                using (var borderPen = new Pen(cyan, 2.2f))
                    g.DrawPath(borderPen, clipPath);
            }

            // Track metadata glass card
            DrawHudCard(g, new Rectangle(174, 16, 290, 148), 12, cyan, 152);
            int tx = 186;
            int maxTw = 452 - tx;

            DrawSmoothText(g, "NOW PLAYING", GetFont("Bahnschrift SemiBold", 12f), cyan, tx, 26f);

            string title = string.IsNullOrEmpty(media.Title) ? "No Track Playing" : media.Title;
            string artist = string.IsNullOrEmpty(media.Artist) ? "Unknown Artist" : media.Artist;
            string album = media.Album ?? "";

            if (title != lastMarqueeTitle)
            {
                lastMarqueeTitle = title;
                marqueeStart = DateTime.UtcNow;
            }

            DrawMusicTextLine(g, title, 26f, FontStyle.Bold, IceWhite, tx, 48, maxTw, true);
            DrawMusicTextLine(g, artist, 18f, FontStyle.Bold, cyan, tx, 86, maxTw, false);
            if (!string.IsNullOrEmpty(album))
                DrawMusicTextLine(g, album, 14f, FontStyle.Regular, IceDim, tx, 118, maxTw, false);

            // Playback progress bar & timestamps
            int barX = 16, barY = 178, barW = 448, barH = 6;
            double prog = 0.0;
            if (media.Duration.TotalSeconds > 0.5)
                prog = Math.Max(0.0, Math.Min(1.0, media.Position.TotalSeconds / media.Duration.TotalSeconds));

            DrawProgressBar(g, new Rectangle(barX, barY, barW, barH), (float)(prog * 100.0),
                trackBg, Color.FromArgb(0, 180, 210), IceWhite, 3);

            int fillW = (int)Math.Round(barW * prog);
            int knobX = barX + fillW;
            int knobY = barY + barH / 2;
            using (var glowBr = new SolidBrush(Color.FromArgb(75, cyan)))
                g.FillEllipse(glowBr, knobX - 10, knobY - 10, 20, 20);
            using (var knobBr = new SolidBrush(IceWhite))
                g.FillEllipse(knobBr, knobX - 5, knobY - 5, 10, 10);

            string posStr = FormatTime(media.Position);
            string durStr = FormatTime(media.Duration);
            Font timeFont = GetFont("Bahnschrift SemiBold", 16f);
            Color textShadow = Color.FromArgb(200, 2, 8, 12);
            DrawSmoothText(g, posStr, timeFont, textShadow, barX + 1.5f, barY + 13.5f);
            DrawSmoothText(g, posStr, timeFont, IceWhite, barX, barY + 12f);
            DrawSmoothTextRight(g, durStr, timeFont, textShadow, barX + barW + 1.5f, barY + 13.5f);
            DrawSmoothTextRight(g, durStr, timeFont, IceWhite, barX + barW, barY + 12f);

            // CAVA Visualizer glass container with floating #E6FFFF peak caps
            Rectangle specCard = new Rectangle(14, 216, 452, 224);
            DrawHudCard(g, specCard, 12, cyan, 144);

            float specX = 22f, specY = 224f, specW = 436f, specH = 208f;
            int nBars = audio.NumBars;
            float pitch = specW / Math.Max(1, nBars);
            float bw = Math.Max(3f, pitch - 1.8f);

            using (var barGrad = new LinearGradientBrush(
                new RectangleF(specX, specY, specW, specH),
                IceWhite, Color.FromArgb(0, 145, 165), 90f))
            using (var peakBr = new SolidBrush(IceWhite))
            {
                var blend = new ColorBlend(3)
                {
                    Colors = new[] { Color.FromArgb(145, 255, 255), cyan, Color.FromArgb(0, 115, 132) },
                    Positions = new[] { 0.0f, 0.25f, 1.0f }
                };
                barGrad.InterpolationColors = blend;

                for (int i = 0; i < nBars; i++)
                {
                    float bx = specX + i * pitch;
                    float bh = Math.Max(3f, audio.Bars[i] * (specH - 8f));
                    float by = specY + specH - bh;
                    g.FillRectangle(barGrad, bx, by, bw, bh);

                    float peakVal = Math.Max(audio.Bars[i], audio.Peaks[i]);
                    if (peakVal > 0.02f)
                    {
                        float peakH = Math.Max(3f, peakVal * (specH - 8f));
                        float peakY = Math.Max(specY, specY + specH - peakH - 3f);
                        g.FillRectangle(peakBr, bx, peakY, bw, 3f);
                    }
                }
            }

            string footer = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "CPU {0:0}% {1:0}°C   ·   GPU {2:0}% {3:0}°C   ·   {4:0.0} GB",
                    sensors.CpuLoad, sensors.CpuTemp, sensors.GpuLoad, sensors.GpuTemp, sensors.RamUsedGb)
                : string.Format(CultureInfo.InvariantCulture, "CPU {0:0}%   ·   GPU {1:0}% {2:0}°C   ·   {3:0.0}/{4:0} GB",
                    sensors.CpuLoad, sensors.GpuLoad, sensors.GpuTemp, sensors.RamUsedGb, sensors.RamTotalGb);
            Font footFont = GetFont("Bahnschrift SemiBold", 14f);
            using (GraphicsPath fGp = RoundedRect(new Rectangle(24, 444, 432, 24), 7))
            using (var fBr = new SolidBrush(Color.FromArgb(165, 3, 12, 16)))
                g.FillPath(fBr, fGp);
            DrawSmoothTextCentered(g, footer, footFont, IceDim, w * 0.5f, 448f);
        }

        // ---------------------------------------------------------------------
        // MODE 2: #00FFFF + #E6FFFF CYAN SYSTEM DASHBOARD (480x480 Square)
        // ---------------------------------------------------------------------
        static void RenderDashboardScreen(Graphics g, int w, int h, Color cyan, Config cfg, HardwareSensors sensors)
        {
            Color ringTrack = Color.FromArgb(14, 52, 62);

            ClearCanvas(g);
            RenderBackground(g, w, h, cfg, cyan, 0.92f, false);
            DrawOuterFrame(g, w, h, cyan);

            DateTime now = DateTime.Now;
            bool is12h = cfg.ClockFormat != "24h";
            string timeStr = is12h
                ? now.ToString("h:mm tt", CultureInfo.InvariantCulture).ToUpperInvariant()
                : now.ToString("HH:mm", CultureInfo.InvariantCulture);
            string dateStr = now.ToString("ddd, dd MMM yyyy", CultureInfo.InvariantCulture).ToUpperInvariant();

            DrawHudCard(g, new Rectangle(16, 12, 448, 76), 12, cyan, 158);
            Font clockFont = GetFont("Bahnschrift SemiBold", 44f);
            DrawSmoothTextCentered(g, timeStr, clockFont, Color.FromArgb(45, cyan), w * 0.5f + 1.5f, 15.5f);
            DrawSmoothTextCentered(g, timeStr, clockFont, IceWhite, w * 0.5f, 14f);
            DrawSmoothTextCentered(g, dateStr, GetFont("Bahnschrift SemiBold", 15f), IceDim, w * 0.5f, 62f);

            Rectangle cpuCard = new Rectangle(16, 96, 216, 214);
            Rectangle gpuCard = new Rectangle(248, 96, 216, 214);

            string cpuCenter = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}°C", sensors.CpuTemp)
                : string.Format(CultureInfo.InvariantCulture, "{0:0}%", sensors.CpuLoad);
            string cpuLine1 = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}%   {1:0} W", sensors.CpuLoad, sensors.CpuPower)
                : string.Format(CultureInfo.InvariantCulture, "{0:0.00} GHz", sensors.CpuGhz);
            string cpuLine2 = sensors.CpuTemp > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.00} GHz", sensors.CpuGhz)
                : "6 CORES";

            DrawHardwareCard(g, cpuCard, "CPU", sensors.CpuShortName,
                sensors.CpuLoad, cpuCenter, cpuLine1, cpuLine2, cyan, ringTrack);

            string gpuLine2 = sensors.GpuHotspot > 0
                ? string.Format(CultureInfo.InvariantCulture, "HOT {0:0}°C", sensors.GpuHotspot)
                : (sensors.GpuClockMHz > 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0} MHz", sensors.GpuClockMHz)
                    : "---");
            DrawHardwareCard(g, gpuCard, "GPU", sensors.GpuShortName,
                sensors.GpuLoad, string.Format(CultureInfo.InvariantCulture, "{0:0}°C", sensors.GpuTemp),
                string.Format(CultureInfo.InvariantCulture, "{0:0}%   {1:0} W", sensors.GpuLoad, sensors.GpuPower),
                gpuLine2,
                cyan, ringTrack);

            Rectangle ramCard = new Rectangle(16, 318, 448, 60);
            DrawHudCard(g, ramCard, 10, cyan, 158);
            DrawSmoothText(g, "MEM", GetFont("Bahnschrift SemiBold", 20f), cyan, 28f, 325f);
            string ramText = string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} GB  ({2:0}%)",
                sensors.RamUsedGb, sensors.RamTotalGb, sensors.RamPercent);
            DrawSmoothTextRight(g, ramText, GetFont("Bahnschrift SemiBold", 15f), IceWhite, 452f, 328f);

            DrawProgressBar(g, new Rectangle(28, 353, 424, 11), sensors.RamPercent,
                ringTrack, Color.FromArgb(0, 170, 200), cyan, 5);

            Rectangle graphCard = new Rectangle(16, 386, 448, 82);
            DrawHudCard(g, graphCard, 10, cyan, 158);
            DrawSmoothText(g, "LOAD", GetFont("Bahnschrift SemiBold", 15f), cyan, 28f, 392f);
            DrawSmoothTextRight(g, "CPU  /  GPU", GetFont("Bahnschrift", 14f), IceDim, 452f, 393f);

            int gx = 28, gy = 414, gw = 424, gh = 46;
            DrawSparklineRange(g, gx, gy, gw, gh, sensors.GetGpuHistorySnapshot(), 0f, 100f, Color.FromArgb(0, 150, 175), 42);
            DrawSparklineRange(g, gx, gy, gw, gh, sensors.GetCpuHistorySnapshot(), 0f, 100f, cyan, 72);
        }

        static void DrawHardwareCard(Graphics g, Rectangle card, string tag, string model,
            float ringPercent, string centerText, string line1, string line2,
            Color cyan, Color ringTrack)
        {
            DrawHudCard(g, card, 12, cyan, 158);

            DrawSmoothText(g, tag, GetFont("Bahnschrift SemiBold", 20f), cyan, card.X + 12, card.Y + 8);
            DrawSmoothTextRight(g, model, GetFont("Bahnschrift", 14f), IceDim, card.Right - 12, card.Y + 11);

            int rSize = 102;
            int rx = card.X + (card.Width - rSize) / 2;
            int ry = card.Y + 36;
            Rectangle arcRect = new Rectangle(rx, ry, rSize, rSize);

            using (var trkPen = new Pen(ringTrack, 9f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(trkPen, arcRect, 135f, 270f);

            float sweep = Math.Max(4f, Math.Min(270f, (ringPercent / 100f) * 270f));
            using (var glowPen = new Pen(Color.FromArgb(55, cyan), 13f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(glowPen, arcRect, 135f, sweep);
            using (var valPen = new Pen(cyan, 9f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(valPen, arcRect, 135f, sweep);

            Font centerFont = GetFont("Bahnschrift SemiBold", centerText.Length <= 4 ? 27f : 22f);
            SizeF cSz = MeasureSmoothText(g, centerText, centerFont);
            DrawSmoothText(g, centerText, centerFont, IceWhite,
                card.X + card.Width * 0.5f - cSz.Width * 0.5f,
                ry + rSize * 0.5f - cSz.Height * 0.5f + 1f);

            DrawSmoothTextCentered(g, line1, GetFont("Bahnschrift SemiBold", 18f), cyan, card.X + card.Width * 0.5f, card.Y + 148f);
            DrawSmoothTextCentered(g, line2, GetFont("Bahnschrift", 14f), IceDim, card.X + card.Width * 0.5f, card.Y + 178f);
        }

        static void DrawSparklineRange(Graphics g, int x, int y, int w, int h, IList<float> values, float minVal, float maxVal, Color color, int fillAlpha)
        {
            if (values == null || values.Count < 2) return;
            int n = values.Count;
            PointF[] pts = new PointF[n];
            float span = Math.Max(1f, maxVal - minVal);
            for (int i = 0; i < n; i++)
            {
                float px = x + (float)i * w / (n - 1);
                float v = Math.Max(minVal, Math.Min(maxVal, values[i]));
                float py = y + h - ((v - minVal) / span) * (h - 4);
                pts[i] = new PointF(px, py);
            }

            PointF[] poly = new PointF[n + 2];
            Array.Copy(pts, 0, poly, 0, n);
            poly[n] = new PointF(x + w, y + h);
            poly[n + 1] = new PointF(x, y + h);

            using (var fillBr = new SolidBrush(Color.FromArgb(fillAlpha, color)))
                g.FillPolygon(fillBr, poly);
            using (var glowPen = new Pen(Color.FromArgb(60, color), 4f))
                g.DrawLines(glowPen, pts);
            using (var linePen = new Pen(color, 2f))
                g.DrawLines(linePen, pts);
        }

        static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        static List<string> WrapText(string text, int maxCharsPerLine, int maxLines)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;
            string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string cur = "";
            foreach (string w in words)
            {
                string next = cur.Length == 0 ? w : cur + " " + w;
                if (next.Length <= maxCharsPerLine)
                {
                    cur = next;
                }
                else
                {
                    if (cur.Length > 0)
                    {
                        lines.Add(cur);
                        if (lines.Count >= maxLines) return lines;
                        cur = w.Length > maxCharsPerLine ? w.Substring(0, maxCharsPerLine) : w;
                    }
                    else
                    {
                        lines.Add(w.Substring(0, maxCharsPerLine));
                        if (lines.Count >= maxLines) return lines;
                        cur = "";
                    }
                }
            }
            if (cur.Length > 0 && lines.Count < maxLines) lines.Add(cur);
            return lines;
        }

        static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max);
        }

        static string FormatTime(TimeSpan ts)
        {
            int totalSec = Math.Max(0, (int)ts.TotalSeconds);
            return string.Format("{0}:{1:00}", totalSec / 60, totalSec % 60);
        }
    }

    // -------------------------------------------------------------------------
    // Universal Real-Time Game FPS Tracker via Windows ETW Present Events
    // Works on NVIDIA, AMD, and Intel GPUs (DX9 / DX10 / DX11 / DX12 / Vulkan)
    // -------------------------------------------------------------------------
    sealed class EtwFpsTracker : IDisposable
    {
        const string SessionName = "NullHUD_FpsTrace";
        const uint EVENT_TRACE_CONTROL_STOP = 1u;
        const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1u;
        const uint WNODE_FLAG_TRACED_GUID = 0x00020000u;
        const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100u;
        const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100u;
        const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000u;
        const ulong INVALID_PROCESSTRACE_HANDLE = unchecked((ulong)-1L);

        static readonly Guid ProviderDxgi = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        static readonly Guid ProviderD3d9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        static readonly Guid ProviderDxgKrnl = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll")]
        static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte traceLevel,
            ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern ulong OpenTraceW(IntPtr logfile);

        [DllImport("advapi32.dll")]
        static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        static extern uint CloseTrace(ulong traceHandle);

        readonly object gate = new object();
        readonly Dictionary<int, List<long>> dxgiFrames = new Dictionary<int, List<long>>();
        readonly Dictionary<int, List<long>> dxgFrames = new Dictionary<int, List<long>>();
        readonly Dictionary<int, List<long>> dxgHistFrames = new Dictionary<int, List<long>>();
        EventRecordCallbackDelegate callbackPin;
        ulong sessionHandle;
        ulong traceHandle = INVALID_PROCESSTRACE_HANDLE;
        IntPtr logfileBuf = IntPtr.Zero;
        IntPtr loggerNameBuf = IntPtr.Zero;
        Thread traceThread;
        volatile bool disposed;
        long totalEvents;
        public long EventCount { get { return Interlocked.Read(ref totalEvents); } }
        public volatile string LastDebug = "";

        static IntPtr AllocTraceProperties()
        {
            const int totalSize = 1024;
            IntPtr p = Marshal.AllocHGlobal(totalSize);
            for (int i = 0; i < totalSize; i += 8) Marshal.WriteInt64(p, i, 0L);
            Marshal.WriteInt32(p, 0x00, totalSize);                              // Wnode.BufferSize
            Marshal.WriteInt32(p, 0x28, 1);                                      // Wnode.ClientContext = QPC
            Marshal.WriteInt32(p, 0x2C, unchecked((int)WNODE_FLAG_TRACED_GUID)); // Wnode.Flags
            Marshal.WriteInt32(p, 0x30, 64);                                     // BufferSize (KB) - headroom for >120-500 FPS
            Marshal.WriteInt32(p, 0x34, 8);                                      // MinimumBuffers
            Marshal.WriteInt32(p, 0x38, 64);                                     // MaximumBuffers
            Marshal.WriteInt32(p, 0x40, unchecked((int)EVENT_TRACE_REAL_TIME_MODE));
            Marshal.WriteInt32(p, 0x44, 1);                                      // FlushTimer = 1 sec
            Marshal.WriteInt32(p, 0x74, 120);                                    // LoggerNameOffset (x64 sizeof = 120)
            return p;
        }

        public string Start()
        {
            if (IntPtr.Size != 8) return "x64-only";

            // Stop any orphaned session from a previous crash/restart
            IntPtr stopProps = AllocTraceProperties();
            try { ControlTraceW(0, SessionName, stopProps, EVENT_TRACE_CONTROL_STOP); }
            finally { Marshal.FreeHGlobal(stopProps); }

            IntPtr props = AllocTraceProperties();
            uint rc;
            try
            {
                rc = StartTraceW(out sessionHandle, SessionName, props);
            }
            finally
            {
                Marshal.FreeHGlobal(props);
            }
            if (rc != 0)
            {
                sessionHandle = 0;
                return "StartTrace err=" + rc;
            }

            Guid gDxgi = ProviderDxgi;
            Guid gD3d9 = ProviderD3d9;
            Guid gDxgk = ProviderDxgKrnl;
            uint e1 = EnableTraceEx2(sessionHandle, ref gDxgi, EVENT_CONTROL_CODE_ENABLE_PROVIDER, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
            uint e2 = EnableTraceEx2(sessionHandle, ref gD3d9, EVENT_CONTROL_CODE_ENABLE_PROVIDER, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
            uint e3 = EnableTraceEx2(sessionHandle, ref gDxgk, EVENT_CONTROL_CODE_ENABLE_PROVIDER, 4, 0x41UL, 0, 0, IntPtr.Zero);

            // Build x64 EVENT_TRACE_LOGFILEW (448 bytes, EventRecordCallback at offset 0x1A8)
            callbackPin = OnEventRecord;
            loggerNameBuf = Marshal.StringToHGlobalUni(SessionName);
            logfileBuf = Marshal.AllocHGlobal(448);
            for (int i = 0; i < 448; i += 8) Marshal.WriteInt64(logfileBuf, i, 0L);
            Marshal.WriteIntPtr(logfileBuf, 0x08, loggerNameBuf);
            Marshal.WriteInt32(logfileBuf, 0x1C, unchecked((int)(PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD)));
            Marshal.WriteIntPtr(logfileBuf, 0x1A8, Marshal.GetFunctionPointerForDelegate(callbackPin));

            traceHandle = OpenTraceW(logfileBuf);
            if (traceHandle == INVALID_PROCESSTRACE_HANDLE || traceHandle == 0)
            {
                int err = Marshal.GetLastWin32Error();
                StopSession();
                return "OpenTrace err=" + err;
            }

            traceThread = new Thread(RunTraceLoop);
            traceThread.IsBackground = true;
            traceThread.Name = "NullHUD_ETW_FPS";
            traceThread.Start();

            return string.Format("OK (dxgi={0},d3d9={1},dxgk={2})", e1, e2, e3);
        }

        void RunTraceLoop()
        {
            try
            {
                ulong[] handles = { traceHandle };
                ProcessTrace(handles, 1u, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        void OnEventRecord(IntPtr rec)
        {
            if (disposed || rec == IntPtr.Zero) return;
            try
            {
                uint provData1 = unchecked((uint)Marshal.ReadInt32(rec, 0x18));
                ushort eventId = unchecked((ushort)Marshal.ReadInt16(rec, 0x28));

                bool isDxgi = (provData1 == 0xCA11C036u && (eventId == 42 || eventId == 55))
                           || (provData1 == 0x783ACA0Au && eventId == 1);
                bool isDxgk = (provData1 == 0x802EC45Au && eventId == 184);
                bool isDxgHist = (provData1 == 0x802EC45Au && eventId == 171);
                if (!isDxgi && !isDxgk && !isDxgHist) return;

                int pid = Marshal.ReadInt32(rec, 0x0C);
                if (pid <= 4) return;
                long ts = Marshal.ReadInt64(rec, 0x10);
                if (ts <= 0) ts = Stopwatch.GetTimestamp();

                bool isFileTime = ts > 100000000000000000L;
                long tickFreq = isFileTime ? 10000000L : Stopwatch.Frequency;
                long cutoff = ts - (tickFreq * 5L) / 2L;
                lock (gate)
                {
                    totalEvents++;
                    var dict = isDxgi ? dxgiFrames : (isDxgk ? dxgFrames : dxgHistFrames);
                    List<long> list;
                    if (!dict.TryGetValue(pid, out list))
                    {
                        if (dict.Count > 128) PruneDict(dict, cutoff);
                        list = new List<long>(256);
                        dict[pid] = list;
                    }
                    list.Add(ts);
                    if (list.Count > 2048 && (list.Count & 63) == 0)
                    {
                        int drop = 0;
                        while (drop < list.Count && list[drop] < cutoff) drop++;
                        if (drop > 0) list.RemoveRange(0, drop);
                    }
                }
            }
            catch { }
        }

        static void PruneDict(Dictionary<int, List<long>> dict, long cutoff)
        {
            var dead = new List<int>();
            foreach (var kv in dict)
            {
                var l = kv.Value;
                if (l.Count == 0 || l[l.Count - 1] < cutoff) dead.Add(kv.Key);
            }
            foreach (int k in dead) dict.Remove(k);
        }

        static float ComputeWindowFps(List<long> list)
        {
            if (list == null || list.Count < 2) return 0f;
            int lastIdx = list.Count - 1;
            long lastTs = list[lastIdx];
            bool isFileTime = lastTs > 100000000000000000L;
            long freq = isFileTime ? 10000000L : Stopwatch.Frequency;
            long nowTs = isFileTime ? DateTime.UtcNow.ToFileTimeUtc() : Stopwatch.GetTimestamp();

            long staleCutoff = nowTs - (freq * 25L) / 10L; // allow 2.5s for 1s ETW FlushTimer + jitter
            if (lastTs < staleCutoff) return 0f;

            long winStart = lastTs - freq; // 1.0s window ending at latest present
            int firstIdx = lastIdx;
            while (firstIdx > 0 && list[firstIdx - 1] >= winStart) firstIdx--;
            int count = lastIdx - firstIdx + 1;
            if (count < 2) return 0f;

            double spanSec = (lastTs - list[firstIdx]) / (double)freq;
            if (spanSec < 0.05) return 0f;
            double fps = (count - 1) / spanSec;
            if (fps < 1.0 || fps > 1500.0) return 0f;
            return (float)fps;
        }

        public float GetFps(int targetPid, Func<int, bool> isExcludedPid)
        {
            lock (gate)
            {
                if (targetPid > 0)
                {
                    float dxgiFps = 0f, dxgFps = 0f, histFps = 0f;
                    List<long> l;
                    if (dxgiFrames.TryGetValue(targetPid, out l)) dxgiFps = ComputeWindowFps(l);
                    if (dxgFrames.TryGetValue(targetPid, out l)) dxgFps = ComputeWindowFps(l);
                    if (dxgHistFrames.TryGetValue(targetPid, out l)) histFps = ComputeWindowFps(l);
                    LastDebug = string.Format(CultureInfo.InvariantCulture, "pid={0} dxgi={1:0} dxg184={2:0} dxg171={3:0}", targetPid, dxgiFps, dxgFps, histFps);

                    float best = dxgiFps;
                    // Prefer DxgKrnl (184 or 171 PresentHistory) when DXGI is bypassed or DLSS Frame Gen outputs higher rate
                    if (dxgFps > 0f && (best <= 0f || dxgFps > best * 1.45f)) best = dxgFps;
                    if (histFps > 0f && (best <= 0f || histFps > best * 1.45f)) best = histFps;
                    if (best > 0f) return best;
                }

                // Fallback: active non-system presenting game process (prefer DXGI/D3D9, then DxgKrnl 184, then DxgKrnl 171)
                float fb = PickBestFromDict(dxgiFrames, isExcludedPid);
                if (fb > 0f) return fb;
                fb = PickBestFromDict(dxgFrames, isExcludedPid);
                if (fb > 0f) return fb;
                return PickBestFromDict(dxgHistFrames, isExcludedPid);
            }
        }

        static float PickBestFromDict(Dictionary<int, List<long>> dict, Func<int, bool> isExcludedPid)
        {
            float bestFps = 0f;
            int bestCount = 0;
            var stale = new List<int>();
            foreach (var kv in dict)
            {
                var l = kv.Value;
                if (l.Count == 0) { stale.Add(kv.Key); continue; }
                long lastTs = l[l.Count - 1];
                bool isFileTime = lastTs > 100000000000000000L;
                long freq = isFileTime ? 10000000L : Stopwatch.Frequency;
                long nowTs = isFileTime ? DateTime.UtcNow.ToFileTimeUtc() : Stopwatch.GetTimestamp();
                if (lastTs < nowTs - freq * 3L)
                {
                    stale.Add(kv.Key);
                    continue;
                }
                if (isExcludedPid != null && isExcludedPid(kv.Key)) continue;
                float fps = ComputeWindowFps(l);
                if (fps >= 5f && (l.Count > bestCount || (l.Count == bestCount && fps > bestFps)))
                {
                    bestCount = l.Count;
                    bestFps = fps;
                }
            }
            foreach (int k in stale) dict.Remove(k);
            return bestFps;
        }

        void StopSession()
        {
            if (traceHandle != INVALID_PROCESSTRACE_HANDLE && traceHandle != 0)
            {
                try { CloseTrace(traceHandle); } catch { }
                traceHandle = INVALID_PROCESSTRACE_HANDLE;
            }
            if (sessionHandle != 0)
            {
                IntPtr p = AllocTraceProperties();
                try { ControlTraceW(sessionHandle, SessionName, p, EVENT_TRACE_CONTROL_STOP); }
                catch { }
                finally { Marshal.FreeHGlobal(p); }
                sessionHandle = 0;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            StopSession();
            if (traceThread != null && traceThread.IsAlive)
            {
                try { traceThread.Join(500); } catch { }
            }
            if (logfileBuf != IntPtr.Zero) { Marshal.FreeHGlobal(logfileBuf); logfileBuf = IntPtr.Zero; }
            if (loggerNameBuf != IntPtr.Zero) { Marshal.FreeHGlobal(loggerNameBuf); loggerNameBuf = IntPtr.Zero; }
        }
    }

    // -------------------------------------------------------------------------
    // Native NullHUD OpenRGB Live Engine & Sleep/Wake Power Sync
    // Drives DeepRGB L8 V5 (Fans + 4-Drop Constant-Speed Cable Cover) and
    // Corsair RAM directly via OpenRGB Background Service (127.0.0.1:6742).
    // Zero OpenRGB GUI / Qt6 crashes, instant blackout on Twinkle Tray / sleep,
    // and instant resume on monitor wake / PC resume / boot.
    // -------------------------------------------------------------------------
    static class OpenRgbPowerSync
    {
        const string Host = "127.0.0.1";
        const int Port = 6742;

        static readonly object gate = new object();
        static volatile bool targetOff;
        static volatile bool syncEnabled = true;
        static volatile bool engineStarted;
        static readonly AutoResetEvent stateEvent = new AutoResetEvent(false);
        static Action<string> logFn;
        public static volatile string LastStatus = "Starting...";

        struct CtrlInfo
        {
            public uint Idx;
            public string Name;
            public int LedCount;
        }

        public static void RequestState(bool off, bool enabled, string activeProfile, string offProfile, Action<string> log)
        {
            syncEnabled = enabled;
            logFn = log;
            if (!enabled)
            {
                LastStatus = "Disabled";
                return;
            }
            lock (gate)
            {
                targetOff = off;
                if (!engineStarted)
                {
                    engineStarted = true;
                    var t = new Thread(EngineLoop) { IsBackground = true, Name = "NullHUD_OpenRGB" };
                    t.Start();
                }
            }
            stateEvent.Set();
        }

        static double fanSpeedSetting = 0.50;
        static double cableSpeedSetting = 1.00;

        public static void SetSpeeds(double fanSpeed, double cableSpeed)
        {
            fanSpeedSetting = Math.Max(0.10, Math.Min(2.00, fanSpeed));
            cableSpeedSetting = Math.Max(0.25, Math.Min(2.50, cableSpeed));
        }

        // CLI helper for instant manual test (--openrgb-off / --openrgb-on)
        public static void ExecuteSync(bool off, string activeProfile, string offProfile, Action<string> log)
        {
            if (off)
            {
                int cleared = SendBlackoutDirect();
                LastStatus = string.Format("OFF ({0} devices black)", cleared);
                if (log != null) log("OpenRgbPowerSync: RGB OFF (cleared " + cleared + " controllers)");
            }
            else
            {
                LastStatus = "ON (Native NullHUD Engine)";
                if (log != null) log("OpenRgbPowerSync: RGB ON (Native NullHUD Engine)");
            }
        }

        static void EngineLoop()
        {
            var sw = Stopwatch.StartNew();
            bool? appliedOff = null;
            TcpClient tcp = null;
            NetworkStream stream = null;
            List<CtrlInfo> ctrls = null;
            int drgbIdx = -1;
            int drgbLeds = 0;
            var ramList = new List<CtrlInfo>();
            byte[] drgbBuf = null;
            byte[] ramBuf = null;
            int frameTick = 0;

            while (true)
            {
                try
                {
                    if (!syncEnabled)
                    {
                        LastStatus = "Disabled";
                        stateEvent.WaitOne(1000);
                        continue;
                    }

                    bool wantOff = targetOff;

                    // Ensure connected to OpenRGB Service (127.0.0.1:6742)
                    if (tcp == null || !tcp.Connected || stream == null)
                    {
                        CloseConn(ref tcp, ref stream);
                        if (!ConnectAndDiscover(out tcp, out stream, out ctrls, out drgbIdx, out drgbLeds, ramList))
                        {
                            LastStatus = "Waiting for OpenRGB Service...";
                            stateEvent.WaitOne(1500);
                            continue;
                        }
                        if (drgbLeds > 0) drgbBuf = AllocLedPacket(drgbLeds);
                        ramBuf = AllocLedPacket(10);
                        appliedOff = null;
                        if (logFn != null) logFn(string.Format("OpenRgbPowerSync: Connected ({0} devices, DRGB={1} LEDs, RAM={2} sticks)", ctrls.Count, drgbLeds, ramList.Count));
                    }

                    if (wantOff)
                    {
                        if (!appliedOff.HasValue || !appliedOff.Value)
                        {
                            int cleared = BlackoutOnStream(stream, ctrls);
                            Thread.Sleep(100);
                            BlackoutOnStream(stream, ctrls);
                            appliedOff = true;
                            LastStatus = string.Format("OFF ({0} devices black)", cleared);
                            if (logFn != null) logFn("OpenRgbPowerSync: RGB OFF (cleared " + cleared + " controllers)");
                        }
                        stateEvent.WaitOne(500);
                        continue;
                    }

                    if (!appliedOff.HasValue || appliedOff.Value)
                    {
                        appliedOff = false;
                        LastStatus = "ON (Native Fans + 4-Drop Cable + RAM)";
                        if (logFn != null) logFn("OpenRgbPowerSync: RGB ON (Native Engine)");
                    }

                    long frameStartMs = sw.ElapsedMilliseconds;
                    double tSec = sw.Elapsed.TotalSeconds;

                    // 1. Render DeepRGB L8 V5 (Fans A3-A5 + 4-Drop PSU Cable A1-A2) at deadline-paced 50 FPS
                    if (drgbIdx >= 0 && drgbLeds >= 267 && drgbBuf != null)
                    {
                        RenderDeepRgbFrame(drgbBuf, tSec);
                        SendPkt(stream, (uint)drgbIdx, 1050, drgbBuf);
                    }

                    // 2. Stagger Corsair RAM sticks (1 stick every 2nd tick -> ~12.5 FPS/stick) so SMBus never stutters the cable cover
                    if ((frameTick & 1) == 0 && ramList.Count > 0)
                    {
                        int ri = (frameTick >> 1) % ramList.Count;
                        int nLeds = ramList[ri].LedCount;
                        if (nLeds > 0)
                        {
                            byte[] rb = (nLeds == 10) ? ramBuf : AllocLedPacket(nLeds);
                            RenderRamVisorFrame(rb, nLeds, tSec, (ri & 1) == 1);
                            SendPkt(stream, ramList[ri].Idx, 1050, rb);
                        }
                    }

                    frameTick++;
                    int remainMs = 20 - (int)(sw.ElapsedMilliseconds - frameStartMs);
                    if (remainMs > 0) stateEvent.WaitOne(remainMs); // Deadline-paced 50 FPS
                }
                catch (Exception ex)
                {
                    CloseConn(ref tcp, ref stream);
                    LastStatus = "Reconnecting (" + ex.Message + ")";
                    stateEvent.WaitOne(1500);
                }
            }
        }

        // Exact 7-stop Cyan (#00FFFF) / Neon Green (#00FF66) / Black looping wave for 9-LED fans
        static readonly byte[] FanStopsR = { 0, 0, 0, 0, 0, 0, 0 };
        static readonly byte[] FanStopsG = { 255, 0, 0, 255, 0, 0, 255 };
        static readonly byte[] FanStopsB = { 102, 0, 0, 255, 0, 0, 102 };

        static void SampleFanGradient(double u, out byte r, out byte g, out byte b)
        {
            u = u - Math.Floor(u);
            double scaled = u * 6.0;
            int i0 = (int)scaled;
            if (i0 < 0) i0 = 0;
            if (i0 > 5) i0 = 5;
            double f = scaled - i0;
            r = (byte)(FanStopsR[i0] + (FanStopsR[i0 + 1] - FanStopsR[i0]) * f);
            g = (byte)(FanStopsG[i0] + (FanStopsG[i0 + 1] - FanStopsG[i0]) * f);
            b = (byte)(FanStopsB[i0] + (FanStopsB[i0 + 1] - FanStopsB[i0]) * f);
        }

        static double Hash12(double x, double y)
        {
            double px = (x * 0.1031) - Math.Floor(x * 0.1031);
            double py = (y * 0.1031) - Math.Floor(y * 0.1031);
            double pz = px;
            double d = px * (py + 33.33) + py * (pz + 33.33) + pz * (px + 33.33);
            px += d; py += d; pz += d;
            double v = (px + py) * pz;
            return v - Math.Floor(v);
        }

        static void SetLed(byte[] pkt, int ledIdx, byte r, byte g, byte b)
        {
            int o = 6 + ledIdx * 4;
            pkt[o] = r;
            pkt[o + 1] = g;
            pkt[o + 2] = b;
            pkt[o + 3] = 0;
        }

        static void RenderDeepRgbFrame(byte[] pkt, double tSec)
        {
            // PSU Cable Covers: Channel A1 (0..119) and Channel A2 (120..239)
            // 4 distinct random drops per wave, constant fast speed, left (0) -> right (19)
            RenderCableCover(pkt, 0, tSec, 0.0);
            RenderCableCover(pkt, 120, tSec, 37.0); // independent wave seed for 2nd cable cover

            // Fans: Channel A3 (240..248), Channel A4 (249..257), Channel A5 (258..266)
            double fanProg = tSec * fanSpeedSetting;
            for (int i = 0; i < 9; i++)
            {
                byte r, g, b;
                SampleFanGradient((i / 9.0) + fanProg, out r, out g, out b);
                SetLed(pkt, 240 + i, r, g, b);
                SetLed(pkt, 249 + i, r, g, b);
                SetLed(pkt, 258 + i, r, g, b);
            }
        }

        static void RenderCableCover(byte[] pkt, int baseLed, double tSec, double seedOffset)
        {
            double cs = cableSpeedSetting;
            double waveRate = 1.55 * cs;
            double headSpeed = 1.58 * Math.Sqrt(cs);
            const double tailLen = 0.26;
            double t = tSec * waveRate;
            double wCur = Math.Floor(t);

            for (int col = 0; col < 6; col++)
            {
                for (int pos = 0; pos < 20; pos++)
                {
                    double pNorm = pos / 19.0;
                    double outR = 0.0, outG = 0.0, outB = 0.0;

                    for (int k = 0; k < 2; k++)
                    {
                        double w = wCur - k;
                        if (w < 0.0) continue;

                        double ws = w + seedOffset;
                        int skip0 = (int)(Hash12(ws, 1.13) * 6.0);
                        int skip1 = (skip0 + 1 + (int)(Hash12(ws, 2.37) * 5.0)) % 6;
                        if (col == skip0 || col == skip1) continue;

                        double delay = Hash12(ws, col + 11.7) * 0.30;
                        double head = (t - w - delay) * headSpeed;
                        double d = head - pNorm;

                        if (d >= 0.0 && d < tailLen)
                        {
                            double u = 1.0 - (d / tailLen);
                            double inten = u * u;
                            bool isCyan = Hash12(ws, col + 27.3) < 0.5;
                            double gVal = 255.0 * inten;
                            double bVal = (isCyan ? 255.0 : 102.0) * inten;
                            if (gVal > outG) outG = gVal;
                            if (bVal > outB) outB = bVal;
                        }
                    }

                    SetLed(pkt, baseLed + col * 20 + pos, (byte)outR, (byte)outG, (byte)outB);
                }
            }
        }

        static void RenderRamVisorFrame(byte[] pkt, int nLeds, double tSec, bool reverse)
        {
            // Smooth opposing Cyan (#00FFFF) & Neon Green (#00FF66) visor sweep
            double phase = (tSec * 0.70) % 2.0;
            bool forward = phase < 1.0;
            double pos = forward ? phase : (2.0 - phase);
            if (reverse) pos = 1.0 - pos;
            bool useCyan = forward ^ reverse;
            double halfWidth = 0.28;

            for (int i = 0; i < nLeds; i++)
            {
                double u = (nLeds > 1) ? (i / (double)(nLeds - 1)) : 0.5;
                double dist = Math.Abs(u - pos);
                if (dist < halfWidth)
                {
                    double inten = 1.0 - (dist / halfWidth);
                    inten = inten * inten;
                    byte g = (byte)(255.0 * inten);
                    byte b = (byte)((useCyan ? 255.0 : 102.0) * inten);
                    SetLed(pkt, i, 0, g, b);
                }
                else
                {
                    SetLed(pkt, i, 0, 0, 0);
                }
            }
        }

        static byte[] AllocLedPacket(int nLeds)
        {
            byte[] payload = new byte[6 + nLeds * 4];
            System.Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, payload, 0, 4);
            System.Buffer.BlockCopy(BitConverter.GetBytes((ushort)nLeds), 0, payload, 4, 2);
            return payload;
        }

        static void CloseConn(ref TcpClient tcp, ref NetworkStream stream)
        {
            try { if (stream != null) stream.Dispose(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
            stream = null;
            tcp = null;
        }

        static DateTime lastServiceStartAttempt = DateTime.MinValue;

        static void TryStartOpenRgbService()
        {
            if ((DateTime.UtcNow - lastServiceStartAttempt).TotalSeconds < 15.0) return;
            lastServiceStartAttempt = DateTime.UtcNow;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = "start OpenRGB",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(4000);
                }
            }
            catch { }
        }

        static bool ConnectAndDiscover(out TcpClient tcp, out NetworkStream stream, out List<CtrlInfo> ctrls,
            out int drgbIdx, out int drgbLeds, List<CtrlInfo> ramList)
        {
            tcp = null; stream = null; ctrls = new List<CtrlInfo>();
            drgbIdx = -1; drgbLeds = 0; ramList.Clear();
            try
            {
                var c = new TcpClient();
                IAsyncResult ar = c.BeginConnect(Host, Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1000)) { c.Close(); TryStartOpenRgbService(); return false; }
                c.EndConnect(ar);
                c.NoDelay = true;
                var s = c.GetStream();
                s.ReadTimeout = 2500;
                s.WriteTimeout = 2500;

                SendPkt(s, 0, 40, BitConverter.GetBytes((uint)4));
                if (RecvId(s, 40) == null) { c.Close(); return false; }
                SendPkt(s, 0, 50, Encoding.ASCII.GetBytes("NullHUD_RGB\0"));

                SendPkt(s, 0, 0, null);
                var cntBuf = RecvId(s, 0);
                if (cntBuf == null || cntBuf.Length < 4) { c.Close(); return false; }
                uint cnt = BitConverter.ToUInt32(cntBuf, 0);

                for (uint i = 0; i < cnt; i++)
                {
                    SendPkt(s, i, 1, BitConverter.GetBytes((uint)4));
                    var d = RecvId(s, 1);
                    if (d == null || d.Length < 12) continue;
                    int o = 8;
                    ushort nLen = BitConverter.ToUInt16(d, o); o += 2;
                    string name = Encoding.ASCII.GetString(d, o, Math.Max(0, nLen - 1));
                    int nCols = ParseV4ColorCount(d);
                    var info = new CtrlInfo { Idx = i, Name = name, LedCount = nCols };
                    ctrls.Add(info);
                    if (name.IndexOf("DeepRGB", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // Ensure A1=120, A2=120 (cable covers), A3=9, A4=9, A5=9 (fans)
                        int[] desiredSizes = { 120, 120, 9, 9, 9 };
                        for (int z = 0; z < desiredSizes.Length; z++)
                        {
                            byte[] rz = new byte[8];
                            System.Buffer.BlockCopy(BitConverter.GetBytes(z), 0, rz, 0, 4);
                            System.Buffer.BlockCopy(BitConverter.GetBytes(desiredSizes[z]), 0, rz, 4, 4);
                            SendPkt(s, i, 1000, rz); // NET_PACKET_ID_RGBCONTROLLER_RESIZEZONE
                        }
                        drgbIdx = (int)i;
                        drgbLeds = 267;
                        info.LedCount = 267;
                    }
                    else if (name.IndexOf("Corsair", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        ramList.Add(info);
                    }
                }

                tcp = c;
                stream = s;
                return ctrls.Count > 0;
            }
            catch
            {
                CloseConn(ref tcp, ref stream);
                return false;
            }
        }

        static int BlackoutOnStream(NetworkStream s, List<CtrlInfo> ctrls)
        {
            int cleared = 0;
            foreach (var c in ctrls)
            {
                if (c.LedCount <= 0 || c.LedCount > 4096) continue;
                SendPkt(s, c.Idx, 1050, AllocLedPacket(c.LedCount));
                cleared++;
            }
            return cleared;
        }

        static int SendBlackoutDirect()
        {
            TcpClient tcp; NetworkStream stream; List<CtrlInfo> ctrls; int di, dl;
            var rams = new List<CtrlInfo>();
            if (!ConnectAndDiscover(out tcp, out stream, out ctrls, out di, out dl, rams)) return 0;
            try
            {
                int n = BlackoutOnStream(stream, ctrls);
                Thread.Sleep(100);
                BlackoutOnStream(stream, ctrls);
                return n;
            }
            finally { CloseConn(ref tcp, ref stream); }
        }

        static void SendPkt(NetworkStream s, uint dev, uint id, byte[] data)
        {
            byte[] hdr = new byte[16];
            hdr[0] = (byte)'O'; hdr[1] = (byte)'R'; hdr[2] = (byte)'G'; hdr[3] = (byte)'B';
            System.Buffer.BlockCopy(BitConverter.GetBytes(dev), 0, hdr, 4, 4);
            System.Buffer.BlockCopy(BitConverter.GetBytes(id), 0, hdr, 8, 4);
            System.Buffer.BlockCopy(BitConverter.GetBytes((uint)(data == null ? 0 : data.Length)), 0, hdr, 12, 4);
            s.Write(hdr, 0, 16);
            if (data != null && data.Length > 0) s.Write(data, 0, data.Length);
        }

        static byte[] ReadExact(NetworkStream s, int n)
        {
            byte[] b = new byte[n];
            int off = 0;
            while (off < n)
            {
                int r = s.Read(b, off, n - off);
                if (r <= 0) throw new IOException("EOF");
                off += r;
            }
            return b;
        }

        static byte[] RecvId(NetworkStream s, uint wantId)
        {
            for (int tries = 0; tries < 8; tries++)
            {
                byte[] hdr = ReadExact(s, 16);
                uint id = BitConverter.ToUInt32(hdr, 8);
                uint sz = BitConverter.ToUInt32(hdr, 12);
                byte[] body = sz > 0 ? ReadExact(s, (int)sz) : new byte[0];
                if (id == wantId) return body;
            }
            return null;
        }

        static void SkipStr(byte[] d, ref int o)
        {
            ushort len = BitConverter.ToUInt16(d, o);
            o += 2 + len;
        }

        static int ParseV4ColorCount(byte[] d)
        {
            try
            {
                int o = 8;
                for (int i = 0; i < 6; i++) SkipStr(d, ref o);
                ushort numModes = BitConverter.ToUInt16(d, o); o += 2;
                o += 4;
                for (int m = 0; m < numModes; m++)
                {
                    SkipStr(d, ref o);
                    o += 48;
                    ushort nModeCols = BitConverter.ToUInt16(d, o); o += 2;
                    o += nModeCols * 4;
                }
                ushort numZones = BitConverter.ToUInt16(d, o); o += 2;
                for (int z = 0; z < numZones; z++)
                {
                    SkipStr(d, ref o);
                    o += 16;
                    ushort mlen = BitConverter.ToUInt16(d, o); o += 2;
                    o += mlen;
                    ushort nSegs = BitConverter.ToUInt16(d, o); o += 2;
                    for (int sg = 0; sg < nSegs; sg++)
                    {
                        SkipStr(d, ref o);
                        o += 12;
                    }
                }
                ushort numLeds = BitConverter.ToUInt16(d, o); o += 2;
                for (int l = 0; l < numLeds; l++)
                {
                    SkipStr(d, ref o);
                    o += 4;
                }
                ushort numColors = BitConverter.ToUInt16(d, o); o += 2;
                if (o + numColors * 4 == d.Length) return numColors;
            }
            catch { }
            return 0;
        }
    }
}
