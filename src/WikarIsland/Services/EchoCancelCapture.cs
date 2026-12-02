using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WikarIsland.Services;

/// <summary>
/// Микрофон с эхоподавлением Windows (Voice Capture DSP — то же, что в Skype и Teams): из звука микрофона
/// вычитается то, что сейчас играет в колонках. Капсулка не слышит саму себя, поэтому её можно перебить
/// любой фразой, даже с колонками. Отдаёт готовый звук 16 кГц, моно, 16 бит.
/// Если DSP недоступен или не запустился — бросает исключение, и голос работает с обычным микрофоном.
/// </summary>
public sealed class EchoCancelCapture : IWaveIn
{
    private static readonly Guid ClsidAec = new("745057C7-F353-4F2D-A7EE-58434477730E");
    private static readonly Guid AecProps = new("6f52c567-0360-4bd2-9617-ccbf1421c939");
    private const int SystemModeId = 2;     // MFPKEY_WMAAECMA_SYSTEM_MODE: 0 — только эхоподавление
    private const int DeviceIndexesId = 4;  // MFPKEY_WMAAECMA_DEVICE_INDEXES: (динамики << 16) | микрофон

    private static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MediaSubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatWaveFormatEx = new("05589f81-c356-11ce-bf01-00aa0055595a");
    private const int DmoOutputIncomplete = 0x01000000;

    private Thread? _thread;
    private volatile bool _stop;
    private readonly ManualResetEventSlim _started = new();
    private Exception? _startError;
    private WasapiOut? _keepAlive;

    public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    /// <summary>Id микрофона, с которого пишем (для слежения за сменой устройства).</summary>
    public string DeviceId { get; private set; } = "";

    public void StartRecording()
    {
        _stop = false;
        _startError = null;
        _started.Reset();
        _thread = new Thread(Run) { IsBackground = true, Name = "Эхоподавление", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_started.Wait(TimeSpan.FromSeconds(6)))
        {
            _stop = true;
            throw new TimeoutException("Эхоподавление не запустилось.");
        }
        if (_startError != null) throw _startError;
    }

    public void StopRecording() => _stop = true;

    public void Dispose()
    {
        _stop = true;
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(1500);
        StopKeepAlive();
    }

    /// <summary>
    /// DSP работает, только пока у динамиков есть открытый поток. Играем тишину — она попадает в ту же дорожку,
    /// что и голос Капсулки, и в микшере отдельной строкой не видна.
    /// </summary>
    private void StartKeepAlive(MMDevice render)
    {
        try
        {
            var silence = new SilenceProvider(new WaveFormat(48000, 16, 2));
            _keepAlive = new WasapiOut(render, AudioClientShareMode.Shared, true, 200);
            _keepAlive.Init(silence);
            _keepAlive.Play();
        }
        catch (Exception ex)
        {
            App.LogError(new InvalidOperationException("Эхоподавление: не удалось открыть динамики", ex));
            StopKeepAlive();
        }
    }

    private void StopKeepAlive()
    {
        WasapiOut? k = _keepAlive;
        _keepAlive = null;
        try { k?.Stop(); } catch { /* уже остановлен */ }
        try { k?.Dispose(); } catch { /* устройство исчезло */ }
    }

    private void Run()
    {
        IMediaObject? dmo = null;
        object? com = null;
        Exception? error = null;
        MediaBuffer? buffer = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice capture = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            MMDevice render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            DeviceId = capture.ID;
            int mic = IndexOf(enumerator, DataFlow.Capture, capture.ID);
            int speaker = IndexOf(enumerator, DataFlow.Render, render.ID);

            StartKeepAlive(render);

            Type type = Type.GetTypeFromCLSID(ClsidAec, true)!;
            com = Activator.CreateInstance(type)!;
            dmo = (IMediaObject)com;
            var props = (IPropertyStore)com;
            SetInt(props, SystemModeId, 0);
            SetInt(props, DeviceIndexesId, (speaker << 16) | (mic & 0xFFFF));
            SetOutputType(dmo);
            Check(dmo.AllocateStreamingResources(), "AllocateStreamingResources");
            buffer = new MediaBuffer(WaveFormat.AverageBytesPerSecond);
        }
        catch (Exception ex)
        {
            _startError = ex;
            Release(dmo, com);
            StopKeepAlive();
            _started.Set();
            return;
        }
        _started.Set();

        byte[] data = new byte[WaveFormat.AverageBytesPerSecond];
        var outputs = new DMO_OUTPUT_DATA_BUFFER[1];
        try
        {
            while (!_stop)
            {
                bool more;
                do
                {
                    buffer.Length = 0;
                    outputs[0] = new DMO_OUTPUT_DATA_BUFFER { pBuffer = buffer };
                    int hr = dmo.ProcessOutput(0, 1, outputs, out _);
                    if (hr < 0) Check(hr, "ProcessOutput");
                    int n = buffer.Length;
                    if (n > 0)
                    {
                        Marshal.Copy(buffer.Data, data, 0, n);
                        DataAvailable?.Invoke(this, new WaveInEventArgs(data, n));
                    }
                    more = (outputs[0].dwStatus & DmoOutputIncomplete) != 0;
                    outputs[0].pBuffer = null;
                }
                while (more && !_stop);
                Thread.Sleep(10);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            try { dmo.FreeStreamingResources(); } catch { /* уже освобождено */ }
            Release(dmo, com);
            buffer.Dispose();
            StopKeepAlive();
            RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        }
    }

    private static int IndexOf(MMDeviceEnumerator enumerator, DataFlow flow, string id)
    {
        MMDeviceCollection all = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
        for (int i = 0; i < all.Count; i++)
            if (all[i].ID == id) return i;
        return -1; // устройство по умолчанию
    }

    private static void Release(IMediaObject? dmo, object? com)
    {
        try
        {
            if (com != null) Marshal.ReleaseComObject(com);
        }
        catch
        {
            // уже освобождён
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException("Эхоподавление: " + what, hr);
    }

    private static void SetInt(IPropertyStore props, int id, int value)
    {
        var key = new PROPERTYKEY { fmtid = AecProps, pid = id };
        var v = new PROPVARIANT { vt = 3, intVal = value }; // VT_I4
        Check(props.SetValue(ref key, ref v), "SetValue " + id);
    }

    private void SetOutputType(IMediaObject dmo)
    {
        IntPtr format = Marshal.AllocCoTaskMem(18);
        try
        {
            // WAVEFORMATEX: PCM, моно, 16 кГц, 16 бит
            Marshal.WriteInt16(format, 0, 1);
            Marshal.WriteInt16(format, 2, (short)WaveFormat.Channels);
            Marshal.WriteInt32(format, 4, WaveFormat.SampleRate);
            Marshal.WriteInt32(format, 8, WaveFormat.AverageBytesPerSecond);
            Marshal.WriteInt16(format, 12, (short)WaveFormat.BlockAlign);
            Marshal.WriteInt16(format, 14, (short)WaveFormat.BitsPerSample);
            Marshal.WriteInt16(format, 16, 0);
            var mt = new DMO_MEDIA_TYPE
            {
                majortype = MediaTypeAudio,
                subtype = MediaSubtypePcm,
                bFixedSizeSamples = 1,
                bTemporalCompression = 0,
                lSampleSize = WaveFormat.BlockAlign,
                formattype = FormatWaveFormatEx,
                pUnk = IntPtr.Zero,
                cbFormat = 18,
                pbFormat = format,
            };
            Check(dmo.SetOutputType(0, ref mt, 0), "SetOutputType");
        }
        finally
        {
            Marshal.FreeCoTaskMem(format);
        }
    }

    // ---------- COM ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public int pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int intVal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DMO_MEDIA_TYPE
    {
        public Guid majortype;
        public Guid subtype;
        public int bFixedSizeSamples;
        public int bTemporalCompression;
        public int lSampleSize;
        public Guid formattype;
        public IntPtr pUnk;
        public int cbFormat;
        public IntPtr pbFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DMO_OUTPUT_DATA_BUFFER
    {
        [MarshalAs(UnmanagedType.Interface)] public IMediaBuffer? pBuffer;
        public int dwStatus;
        public long rtTimestamp;
        public long rtTimelength;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("D8AD0F58-5494-4102-97C5-EC798E59BCF4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaObject
    {
        [PreserveSig] int GetStreamCount(out int inputs, out int outputs);
        [PreserveSig] int GetInputStreamInfo(int index, out int flags);
        [PreserveSig] int GetOutputStreamInfo(int index, out int flags);
        [PreserveSig] int GetInputType(int index, int typeIndex, IntPtr type);
        [PreserveSig] int GetOutputType(int index, int typeIndex, IntPtr type);
        [PreserveSig] int SetInputType(int index, IntPtr type, int flags);
        [PreserveSig] int SetOutputType(int index, ref DMO_MEDIA_TYPE type, int flags);
        [PreserveSig] int GetInputCurrentType(int index, IntPtr type);
        [PreserveSig] int GetOutputCurrentType(int index, IntPtr type);
        [PreserveSig] int GetInputSizeInfo(int index, out int size, out int lookahead, out int alignment);
        [PreserveSig] int GetOutputSizeInfo(int index, out int size, out int alignment);
        [PreserveSig] int GetInputMaxLatency(int index, out long latency);
        [PreserveSig] int SetInputMaxLatency(int index, long latency);
        [PreserveSig] int Flush();
        [PreserveSig] int Discontinuity(int index);
        [PreserveSig] int AllocateStreamingResources();
        [PreserveSig] int FreeStreamingResources();
        [PreserveSig] int GetInputStatus(int index, out int flags);
        [PreserveSig] int ProcessInput(int index, IntPtr buffer, int flags, long timestamp, long timelength);
        [PreserveSig] int ProcessOutput(int flags, int count,
            [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] DMO_OUTPUT_DATA_BUFFER[] buffers, out int status);
        [PreserveSig] int Lock(int lockIt);
    }

    // свой объект отдаём в COM: интерфейс и класс должны быть открытыми, иначе Windows их не увидит
    [ComImport, ComVisible(true), Guid("59eff8b9-938c-4a26-82f2-95cb84cdc837"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMediaBuffer
    {
        [PreserveSig] int SetLength(int length);
        [PreserveSig] int GetMaxLength(out int length);
        [PreserveSig] int GetBufferAndLength(IntPtr buffer, IntPtr length);
    }

    /// <summary>Буфер, куда DSP пишет обработанный звук.</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class MediaBuffer : IMediaBuffer, IDisposable
    {
        private readonly int _max;
        public IntPtr Data { get; private set; }
        public int Length { get; set; }

        public MediaBuffer(int max)
        {
            _max = max;
            Data = Marshal.AllocCoTaskMem(max);
        }

        public int SetLength(int length)
        {
            if (length < 0 || length > _max) return unchecked((int)0x80070057); // E_INVALIDARG
            Length = length;
            return 0;
        }

        public int GetMaxLength(out int length)
        {
            length = _max;
            return 0;
        }

        public int GetBufferAndLength(IntPtr buffer, IntPtr length)
        {
            if (buffer != IntPtr.Zero) Marshal.WriteIntPtr(buffer, Data);
            if (length != IntPtr.Zero) Marshal.WriteInt32(length, Length);
            return 0;
        }

        public void Dispose()
        {
            if (Data == IntPtr.Zero) return;
            Marshal.FreeCoTaskMem(Data);
            Data = IntPtr.Zero;
        }
    }
}
