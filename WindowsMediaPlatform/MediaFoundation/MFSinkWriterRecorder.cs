using ImageServer;
using MediaFoundation;
using MediaFoundation.Misc;
using MediaFoundation.ReadWrite;
using MediaFoundation.Transform;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tools;

namespace WindowsMediaPlatform.MediaFoundation
{
    // Owns the IMFSinkWriter lifecycle and all recording state.
    // Used by both MF and DS capture frame sources so encoding logic is not duplicated.
    //
    // Two entry points depending on how the capture side delivers frames:
    //   StartRecording(filename, inputType)      — MF path: NV12 → NVENC, SW encoder fallback
    //   StartRecording(filename, width, height)  — DS path: RGB32 → NVENC, no SW fallback
    //
    // Frame delivery:
    //   WriteSample(IMFSample)                   — MF path: handles timing + routes to writer or encoder
    //   WriteSampleFromBuffer(double, IntPtr, int) — DS path: wraps raw bytes as IMFSample then commits
    public class MFSinkWriterRecorder
    {
        // CODECAPI_AVEncMPVGOPSize, from codecapi.h.
        private static readonly Guid AVEncMPVGOPSize = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");

        private IMFSinkWriter writer;
        private int sink_stream;
        private MediaFoundationTransform encoder;
        private bool flushing;
        private volatile bool finalisingWriter;
        private bool hasBegun;
        private TimeSpan firstSampleTime;
        private long firstSampleTicks;
        private int receivedFrameCount;
        private TimeSpan receivedDuration;
        private TimeSpan recordingTargetLength;
        private readonly object writerLocker = new object();
        private readonly List<FrameTime> frameTimes = new List<FrameTime>();
        private readonly VideoConfig videoConfig;

        // Set while the capture device is away, e.g. its cable was knocked, and the recording is kept open for it to
        // come back to. See Suspend.
        private bool suspended;
        // The device is back and its next frame is the first after the gap.
        private bool resumed;
        private DateTime lastSampleReceived;
        private readonly object timingLocker = new object();

        // What the writer was set up to be given, to tell whether a device that has come back still fits it.
        private Guid inputSubType;
        private int inputWidth;
        private int inputHeight;
        private bool passthrough;

        // The MP4 only gets the H.264 parameter sets when it's finalised, so they're saved alongside it as soon as the
        // encoder has them, for repairing it if it never is (see Mp4Repair).
        private bool parameterSetsSaved;

        // Frames in a row that couldn't be written, and how many before it's taken that no more can be.
        private int failedWrites;
        private const int maxFailedWrites = 30;

        public bool Recording { get; private set; }
        public bool Suspended { get { return suspended && Recording; } }
        public string Filename { get; private set; }
        public bool RecordNextFrameTime { get; set; }
        public bool ManualRecording { get; set; }
        public bool Finalising => flushing || encoder != null || finalisingWriter;
        public FileFormats FileFormat { get; set; }

        public enum FileFormats { WMV, mp4 }

        public FrameTime[] FrameTimes
        {
            get
            {
                lock (frameTimes)
                {
                    return frameTimes.ToArray();
                }
            }
        }

        public MFSinkWriterRecorder(VideoConfig videoConfig)
        {
            this.videoConfig = videoConfig;
            FileFormat = FileFormats.mp4;
        }

        // --- MF path: NV12 → NVENC → H264. Falls back to software encoder on failure.
        // Pass isPassthrough=true when the source already outputs H264 (direct write, no encode).
        public bool StartRecording(string filename, IMFMediaType inputType, bool isPassthrough = false)
        {
            if (isPassthrough)
                return StartPassthrough(filename, inputType);

            if (inputType == null)
                return false;

            IMFMediaType h264Type = null;
            try
            {
                Logger.VideoLog.LogCall(this);
                ResetState(filename);
                RememberInput(inputType);

                lock (writerLocker)
                {
                    int targetHeight = videoConfig.RecordResolution;
                    int targetWidth = GetWidth(inputType, targetHeight);
                    int frameRate = videoConfig.RecordFrameRate;

                    h264Type = BuildH264OutputType(targetWidth, targetHeight, frameRate, inputType);

                    HResult hr = CreateSinkWriter(out writer);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.AddStream(h264Type, out sink_stream);
                    MFError.ThrowExceptionForHR(hr);

                    SetEncoderInputType(inputType, frameRate);

                    MFHelper.LogSinkWriterTransforms(this, writer, sink_stream);

                    Recording = true;
                    RecordNextFrameTime = true;
                    lock (frameTimes) { frameTimes.Clear(); }
                }

                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                Logger.VideoLog.Log(this, "Hardware recording setup failed, falling back to software");
                StopRecording();
                return StartSoftware(filename, inputType);
            }
            finally
            {
                MFHelper.SafeRelease(h264Type);
            }
        }

        // --- DS path: RGB32 at given dimensions → NVENC → H264. No software fallback.
        public bool StartRecording(string filename, int width, int height)
        {
            IMFMediaType h264Type = null;
            IMFMediaType rgb32Type = null;
            try
            {
                Logger.VideoLog.LogCall(this);
                ResetState(filename);

                lock (writerLocker)
                {
                    int targetHeight = videoConfig.RecordResolution;
                    double aspect = (double)width / height;
                    double[] validAspects = new double[] { 4.0 / 3.0, 16.0 / 9.0 };
                    aspect = validAspects.OrderBy(a => Math.Abs(a - aspect)).First();
                    int targetWidth = ((int)(aspect * targetHeight) / 10) * 10;
                    int frameRate = videoConfig.RecordFrameRate;

                    h264Type = BuildH264OutputType(targetWidth, targetHeight, frameRate, null);

                    HResult hr;

                    hr = MFExtern.MFCreateMediaType(out rgb32Type);
                    MFError.ThrowExceptionForHR(hr);

                    hr = rgb32Type.SetGUID(MFAttributesClsid.MF_MT_MAJOR_TYPE, MFMediaType.Video);
                    MFError.ThrowExceptionForHR(hr);

                    hr = rgb32Type.SetGUID(MFAttributesClsid.MF_MT_SUBTYPE, MFMediaType.RGB32);
                    MFError.ThrowExceptionForHR(hr);

                    hr = MFExtern.MFSetAttributeSize(rgb32Type, MFAttributesClsid.MF_MT_FRAME_SIZE, width, height);
                    MFError.ThrowExceptionForHR(hr);

                    hr = MFExtern.MFSetAttributeRatio(rgb32Type, MFAttributesClsid.MF_MT_FRAME_RATE, frameRate, 1);
                    MFError.ThrowExceptionForHR(hr);

                    hr = rgb32Type.SetUINT32(MFAttributesClsid.MF_MT_INTERLACE_MODE, 2);
                    MFError.ThrowExceptionForHR(hr);

                    hr = MFExtern.MFSetAttributeRatio(rgb32Type, MFAttributesClsid.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
                    MFError.ThrowExceptionForHR(hr);

                    // Negative stride = bottom-up, matching DS color space converter output
                    hr = rgb32Type.SetUINT32(MFAttributesClsid.MF_MT_DEFAULT_STRIDE, -(width * 4));
                    MFError.ThrowExceptionForHR(hr);

                    hr = CreateSinkWriter(out writer);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.AddStream(h264Type, out sink_stream);
                    MFError.ThrowExceptionForHR(hr);

                    SetEncoderInputType(rgb32Type, frameRate);

                    MFHelper.LogSinkWriterTransforms(this, writer, sink_stream);

                    Recording = true;
                    RecordNextFrameTime = true;
                    lock (frameTimes) { frameTimes.Clear(); }
                }

                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                Logger.VideoLog.Log(this, "DS→MF recording setup failed");
                StopRecording();
                return false;
            }
            finally
            {
                MFHelper.SafeRelease(h264Type);
                MFHelper.SafeRelease(rgb32Type);
            }
        }

        private bool StartPassthrough(string filename, IMFMediaType h264InputType)
        {
            try
            {
                Logger.VideoLog.LogCall(this);
                ResetState(filename);
                passthrough = true;

                lock (writerLocker)
                {
                    HResult hr = CreateSinkWriter(out writer);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.AddStream(h264InputType, out sink_stream);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.SetInputMediaType(sink_stream, h264InputType, null);
                    MFError.ThrowExceptionForHR(hr);

                    MFHelper.LogSinkWriterTransforms(this, writer, sink_stream);

                    Recording = true;
                    RecordNextFrameTime = true;
                    lock (frameTimes) { frameTimes.Clear(); }
                }

                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                StopRecording();
                return false;
            }
        }

        private bool StartSoftware(string filename, IMFMediaType inputType)
        {
            IMFMediaType format = null;
            try
            {
                Logger.VideoLog.LogCall(this);
                ResetState(filename);
                RememberInput(inputType);

                lock (writerLocker)
                {
                    CreateEncoder(inputType);

                    if (encoder == null)
                        return false;

                    format = encoder.GetOutputCurrentType();

                    if (format == null)
                        return false;

                    HResult hr = CreateSinkWriter(out writer);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.AddStream(format, out sink_stream);
                    MFError.ThrowExceptionForHR(hr);

                    hr = writer.SetInputMediaType(sink_stream, format, null);
                    MFError.ThrowExceptionForHR(hr);

                    MFHelper.LogSinkWriterTransforms(this, writer, sink_stream);

                    Recording = true;
                    RecordNextFrameTime = true;
                    lock (frameTimes) { frameTimes.Clear(); }
                }

                return true;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                StopRecording();
                return false;
            }
            finally
            {
                MFHelper.SafeRelease(format);
            }
        }

        public void StopRecording()
        {
            bool wasSuspended;
            lock (timingLocker)
            {
                wasSuspended = EndRecording();
            }

            // The file is finished off on a frame that arrives after this, see CommitSample. None will from a device
            // that's away, so it's done here.
            if (wasSuspended)
            {
                lock (writerLocker)
                {
                    if (finalisingWriter)
                        return;

                    finalisingWriter = true;
                    flushing = false;
                }
                Task.Run(() => FlushFinalize());
            }
        }

        // Call with timingLocker held. True if the recording was waiting for its device to come back.
        private bool EndRecording()
        {
            if (!Recording)
                return false;

            Recording = false;
            recordingTargetLength = receivedDuration;
            Logger.VideoLog.Log(this, "StopRecording", "Length " + receivedDuration);
            flushing = true;

            bool wasSuspended = suspended;
            suspended = false;
            resumed = false;
            return wasSuspended;
        }

        // The capture device has gone, e.g. its cable was knocked, and is about to be reconnected. The recording used
        // to be ended here and a new one begun once the device was back, under the same file name, which deleted
        // everything recorded up to then. It's kept open, and the frames carry on into the same file when the device
        // returns. See Resume.
        public void Suspend()
        {
            lock (timingLocker)
            {
                if (!Recording || suspended)
                    return;

                suspended = true;
                resumed = false;

                // The time of the last frame before the gap. With that of the first after it, see CalculateSampleTime,
                // it's what lets a replay find the right place in the video either side.
                if (receivedFrameCount > 0)
                {
                    lock (frameTimes)
                    {
                        if (frameTimes.Count == 0 || frameTimes[frameTimes.Count - 1].Frame != receivedFrameCount)
                        {
                            frameTimes.Add(new FrameTime() { Frame = receivedFrameCount, Time = lastSampleReceived, Seconds = receivedDuration.TotalSeconds });
                        }
                    }
                }
            }

            Logger.VideoLog.Log(this, "Suspend", "The device has gone. Recording kept open at " + receivedDuration);
        }

        // The device is back. False if the recording can't carry on with the frames it now gives, when it's for the
        // caller to end it.
        public bool Resume(IMFMediaType inputType)
        {
            lock (timingLocker)
            {
                if (!suspended || !Recording)
                    return Recording;

                if (!SameInput(inputType))
                    return false;

                suspended = false;
                resumed = true;
            }

            Logger.VideoLog.Log(this, "Resume", "The device is back. Recording carries on from " + receivedDuration);
            return true;
        }

        private void RememberInput(IMFMediaType inputType)
        {
            if (inputType == null)
                return;

            inputType.GetGUID(MFAttributesClsid.MF_MT_SUBTYPE, out inputSubType);
            MFExtern.MFGetAttributeSize(inputType, MFAttributesClsid.MF_MT_FRAME_SIZE, out inputWidth, out inputHeight);
        }

        private bool SameInput(IMFMediaType inputType)
        {
            // H.264 passed straight through from the device begins again with parameter sets of its own, and the file
            // only holds the first.
            if (passthrough || inputType == null || inputSubType == Guid.Empty)
                return false;

            Guid subType;
            if (MFHelper.Failed(inputType.GetGUID(MFAttributesClsid.MF_MT_SUBTYPE, out subType)))
                return false;

            int width;
            int height;
            if (MFHelper.Failed(MFExtern.MFGetAttributeSize(inputType, MFAttributesClsid.MF_MT_FRAME_SIZE, out width, out height)))
                return false;

            return subType == inputSubType && width == inputWidth && height == inputHeight;
        }

        // --- Frame delivery: MF path ---
        // Calculates normalised sample time, then routes to encoder (SW) or writer (NVENC/passthrough).
        // Encoder is checked first: in the SW path both encoder and writer are non-null, and raw frames
        // must go to the encoder rather than directly to the writer which expects compressed output.
        public void WriteSample(IMFSample sample)
        {
            if ((!Recording && !flushing) || suspended)
                return;

            TimeSpan normalizedTime = CalculateSampleTime(sample);
            sample.SetSampleTime(normalizedTime.Ticks);

            if (encoder != null)
            {
                encoder.ProcessInput(sample);
            }
            else if (writer != null)
            {
                CommitSample(sample, normalizedTime);
            }
        }

        // Drains the software encoder's output queue. Called from ProcessImage.
        public void ProcessEncoderOutput()
        {
            if (encoder == null)
                return;

            try
            {
                HResult hr = encoder.ProcessOutput();
                MFError.ThrowExceptionForHR(hr);
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                StopRecording();
            }
        }

        // --- Frame delivery: DS path ---
        // Converts raw DS callback bytes to an IMFSample and commits it to the sink writer.
        public void WriteSampleFromBuffer(double sampleTime, IntPtr buffer, int bufferLen)
        {
            if ((!Recording && !flushing) || buffer == IntPtr.Zero || bufferLen == 0)
                return;

            long sampleTicks = (long)(sampleTime * 10_000_000);

            receivedFrameCount++;
            if (receivedFrameCount == 1)
                firstSampleTicks = sampleTicks;

            long normalizedTicks = sampleTicks - firstSampleTicks;
            receivedDuration = TimeSpan.FromTicks(normalizedTicks);

            if (RecordNextFrameTime)
            {
                lock (frameTimes)
                {
                    frameTimes.Add(new FrameTime() { Frame = receivedFrameCount, Time = DateTime.Now, Seconds = receivedDuration.TotalSeconds });
                }

                RecordNextFrameTime = false;
            }

            IMFSample sample = null;
            IMFMediaBuffer mfBuffer = null;

            try
            {
                HResult hr = MFExtern.MFCreateMemoryBuffer(bufferLen, out mfBuffer);
                MFError.ThrowExceptionForHR(hr);

                IntPtr dst;
                int maxLen;
                int curLen;

                hr = mfBuffer.Lock(out dst, out maxLen, out curLen);
                MFError.ThrowExceptionForHR(hr);

                MFHelper.CopyMemory(dst, buffer, (uint)bufferLen);

                hr = mfBuffer.Unlock();
                MFError.ThrowExceptionForHR(hr);

                hr = mfBuffer.SetCurrentLength(bufferLen);
                MFError.ThrowExceptionForHR(hr);

                hr = MFExtern.MFCreateSample(out sample);
                MFError.ThrowExceptionForHR(hr);

                hr = sample.AddBuffer(mfBuffer);
                MFError.ThrowExceptionForHR(hr);

                hr = sample.SetSampleTime(normalizedTicks);
                MFError.ThrowExceptionForHR(hr);

                long duration = (long)(10_000_000.0 / videoConfig.VideoMode.FrameRate);
                hr = sample.SetSampleDuration(duration);
                MFError.ThrowExceptionForHR(hr);

                CommitSample(sample, receivedDuration);
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
                StopRecording();
            }
            finally
            {
                MFHelper.SafeRelease(mfBuffer);
                MFHelper.SafeRelease(sample);
            }
        }

        public void CleanUp()
        {
            // Not StopRecording: the file is finished below, before this returns, not on a task.
            lock (timingLocker)
            {
                EndRecording();
            }

            lock (writerLocker)
            {
                if (writer != null)
                {
                    try
                    {
                        writer.Flush(0);
                        writer.Finalize_();
                    }
                    catch (Exception e)
                    {
                        Logger.VideoLog.LogException(this, e);
                    }

                    MFHelper.SafeRelease(writer);
                    writer = null;
                }
            }

            encoder?.Dispose();
            encoder = null;
            flushing = false;
        }

        // --- Internals ---

        private TimeSpan CalculateSampleTime(IMFSample sample)
        {
            lock (timingLocker)
            {
                receivedFrameCount++;

                TimeSpan sampleTime = sample.GetSampleTime();

                if (receivedFrameCount == 1)
                {
                    firstSampleTime = sampleTime;
                }
                else if (resumed)
                {
                    // The first frame from a device that went away and came back, see Suspend. Its clock began again,
                    // so the frame is put straight after the last one: the video has a cut in it, not a gap, and plays
                    // and steps through as any other. Where it is in real time is in the frame times.
                    firstSampleTime = sampleTime - (receivedDuration + FrameInterval());
                }

                TimeSpan normalizedTime = sampleTime - firstSampleTime;
                receivedDuration = normalizedTime;
                lastSampleReceived = DateTime.Now;

                if (RecordNextFrameTime || resumed)
                {
                    lock (frameTimes)
                    {
                        frameTimes.Add(new FrameTime() { Frame = receivedFrameCount, Time = lastSampleReceived, Seconds = normalizedTime.TotalSeconds });
                    }

                    RecordNextFrameTime = false;
                }

                resumed = false;
                return normalizedTime;
            }
        }

        private TimeSpan FrameInterval()
        {
            float frameRate = videoConfig.VideoMode != null ? videoConfig.VideoMode.FrameRate : 0;
            if (frameRate < 1 || frameRate > 1000)
            {
                frameRate = 30;
            }

            return TimeSpan.FromSeconds(1.0 / frameRate);
        }

        private void CommitSample(IMFSample sample, TimeSpan sampleTime)
        {
            lock (writerLocker)
            {
                if (writer == null || sample == null)
                    return;

                HResult hr = HResult.S_OK;

                if (!hasBegun)
                {
                    hr = writer.BeginWriting();
                    hasBegun = MFHelper.Succeeded(hr);
                }

                if (hasBegun)
                {
                    hr = writer.WriteSample(sink_stream, sample);
                }

                if (MFHelper.Failed(hr))
                {
                    WriteFailed(hr);
                    return;
                }

                failedWrites = 0;
                SaveParameterSets();

                if (flushing && sampleTime >= recordingTargetLength)
                {
                    Logger.VideoLog.LogCall(this, "Final Length " + sampleTime);
                    // Must not call writer.Flush/Finalize_ from within the MF async callback
                    // (OnReadSample → WriteSample → CommitSample) — MF's pipeline cannot drain
                    // until this callback returns, so any blocking call here deadlocks.
                    // Set flushing=false first to gate out new frames, then finalize off-thread.
                    finalisingWriter = true;
                    flushing = false;
                    Task.Run(() => FlushFinalize());
                }
            }
        }

        // The disk is full or gone, or the encoder has failed. This used to go on for the rest of the race with nothing
        // being recorded and nothing to show it, and as finishing the file was after the write that failed, it never was.
        // Call with writerLocker held.
        private void WriteFailed(HResult hr)
        {
            failedWrites++;
            if (failedWrites == 1)
            {
                Logger.VideoLog.Log(this, "Couldn't write to " + Filename + " after " + receivedDuration, hr.ToString() + " " + MFError.GetErrorText(hr), Logger.LogType.Error);
            }

            if (failedWrites < maxFailedWrites && !flushing)
                return;

            Logger.VideoLog.Log(this, "Ending the recording, as it can't be written to", Filename, Logger.LogType.Error);
            lock (timingLocker)
            {
                EndRecording();
            }

            // See CommitSample for why it's not done here.
            finalisingWriter = true;
            flushing = false;
            Task.Run(() => FlushFinalize());
        }

        private void SaveParameterSets()
        {
            // The encoder has them after its first few frames, but not tried forever in case it never does. Not
            // needed when passing through H.264, which has them in the stream.
            if (parameterSetsSaved || receivedFrameCount % 5 != 0 || receivedFrameCount > 3000)
                return;

            try
            {
                byte[] sequenceHeader;
                if (encoder != null)
                {
                    sequenceHeader = MFHelper.GetSequenceHeader(encoder.GetOutputCurrentType());
                }
                else
                {
                    sequenceHeader = MFHelper.GetSinkWriterSequenceHeader(writer, sink_stream);
                }

                if (sequenceHeader == null)
                    return;

                parameterSetsSaved = true;
                File.WriteAllBytes(Mp4Repair.GetParameterSetsFilename(Filename), sequenceHeader);
            }
            catch (Exception e)
            {
                parameterSetsSaved = true;
                Logger.VideoLog.LogException(this, e);
            }
        }

        private void FlushFinalize()
        {
            Logger.VideoLog.LogCall(this);

            IMFSinkWriter writerToFinalize = null;
            try
            {
                HResult hr;

                if (encoder != null)
                {
                    hr = encoder.Flush();
                    MFError.ThrowExceptionForHR(hr);
                }

                lock (writerLocker)
                {
                    writerToFinalize = writer;
                    writer = null;
                }

                if (writerToFinalize != null)
                {
                    hr = writerToFinalize.Finalize_();
                    MFError.ThrowExceptionForHR(hr);
                }

                encoder?.Dispose();
                encoder = null;
            }
            catch (Exception e)
            {
                Logger.VideoLog.LogException(this, e);
            }
            finally
            {
                // Whether or not that worked: it has the file open.
                MFHelper.SafeRelease(writerToFinalize);
                MFHelper.SafeRelease(writer);
                writer = null;
                flushing = false;
                finalisingWriter = false;
            }
        }

        private void ResetState(string filename)
        {
            // One kept open for a device that never came back is finished first, so the file isn't left without its index.
            if (Suspended)
                CleanUp();

            Filename = filename + "." + FileFormat.ToString().ToLower();
            hasBegun = false;
            failedWrites = 0;

            if (Recording)
                StopRecording();

            flushing = false;
            suspended = false;
            resumed = false;
            passthrough = false;
            inputSubType = Guid.Empty;
            receivedDuration = TimeSpan.Zero;
            recordingTargetLength = TimeSpan.Zero;
            firstSampleTime = TimeSpan.Zero;
            firstSampleTicks = 0;
            receivedFrameCount = 0;

            if (File.Exists(Filename))
                File.Delete(Filename);

            // Not left from a recording this replaces.
            parameterSetsSaved = false;
            string parameterSets = Mp4Repair.GetParameterSetsFilename(Filename);
            if (File.Exists(parameterSets))
                File.Delete(parameterSets);
        }

        private HResult CreateSinkWriter(out IMFSinkWriter sinkWriter)
        {
            IMFAttributes attributes = null;
            try
            {
                HResult hr = MFExtern.MFCreateAttributes(out attributes, 2);
                if (MFHelper.Failed(hr)) { sinkWriter = null; return hr; }

                hr = attributes.SetUINT32(MFAttributesClsid.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, videoConfig.HardwareAcceleration ? 1 : 0);
                if (MFHelper.Failed(hr)) { sinkWriter = null; return hr; }

                hr = attributes.SetUINT32(MFAttributesClsid.MF_LOW_LATENCY, 1);
                if (MFHelper.Failed(hr)) { sinkWriter = null; return hr; }

                return MFExtern.MFCreateSinkWriterFromURL(Filename, null, attributes, out sinkWriter);
            }
            finally
            {
                MFHelper.SafeRelease(attributes);
            }
        }

        /// <summary>
        /// Sets the raw input type of the stream the sink writer encodes, along with the encoder settings,
        /// or without them when the encoder rejects them.
        /// </summary>
        private void SetEncoderInputType(IMFMediaType inputType, int frameRate)
        {
            IMFAttributes encodingParameters;
            HResult hr = MFExtern.MFCreateAttributes(out encodingParameters, 1);
            MFError.ThrowExceptionForHR(hr);

            try
            {
                hr = encodingParameters.SetUINT32(AVEncMPVGOPSize, H264Encoder.GetKeyframeSpacing(frameRate));
                MFError.ThrowExceptionForHR(hr);

                hr = writer.SetInputMediaType(sink_stream, inputType, encodingParameters);
                if (MFHelper.Failed(hr))
                {
                    // An encoder may reject a setting: record with its defaults rather than not at all.
                    Logger.VideoLog.Log(this, "Encoder rejected its settings (" + hr + "), using its defaults");
                    hr = writer.SetInputMediaType(sink_stream, inputType, null);
                }
                MFError.ThrowExceptionForHR(hr);
            }
            finally
            {
                MFHelper.SafeRelease(encodingParameters);
            }
        }

        private IMFMediaType BuildH264OutputType(int targetWidth, int targetHeight, int frameRate, IMFMediaType pixelAspectSource)
        {
            IMFMediaType h264Type = null;
            try
            {
                HResult hr;

                hr = MFExtern.MFCreateMediaType(out h264Type);
                MFError.ThrowExceptionForHR(hr);

                hr = h264Type.SetGUID(MFAttributesClsid.MF_MT_MAJOR_TYPE, MFMediaType.Video);
                MFError.ThrowExceptionForHR(hr);

                hr = h264Type.SetGUID(MFAttributesClsid.MF_MT_SUBTYPE, MFMediaType.H264);
                MFError.ThrowExceptionForHR(hr);

                hr = MFExtern.MFSetAttributeSize(h264Type, MFAttributesClsid.MF_MT_FRAME_SIZE, targetWidth, targetHeight);
                MFError.ThrowExceptionForHR(hr);

                hr = MFExtern.MFSetAttributeRatio(h264Type, MFAttributesClsid.MF_MT_FRAME_RATE, frameRate, 1);
                MFError.ThrowExceptionForHR(hr);

                hr = h264Type.SetUINT32(MFAttributesClsid.MF_MT_INTERLACE_MODE, 2); // Progressive
                MFError.ThrowExceptionForHR(hr);

                if (pixelAspectSource != null)
                    MFHelper.CopyAttribute(pixelAspectSource, h264Type, MFAttributesClsid.MF_MT_PIXEL_ASPECT_RATIO);
                else
                    MFExtern.MFSetAttributeRatio(h264Type, MFAttributesClsid.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

                int bitRate = H264Encoder.GetBitRate(targetWidth, targetHeight, frameRate);
                hr = h264Type.SetUINT32(MFAttributesClsid.MF_MT_AVG_BITRATE, bitRate);
                MFError.ThrowExceptionForHR(hr);

                hr = h264Type.SetUINT32(MFAttributesClsid.MF_MT_MPEG2_PROFILE, 77); // Main
                MFError.ThrowExceptionForHR(hr);

                return h264Type;
            }
            catch
            {
                MFHelper.SafeRelease(h264Type);
                throw;
            }
        }

        private void CreateEncoder(IMFMediaType inputType)
        {
            int height = videoConfig.RecordResolution;
            int width = GetWidth(inputType, height);
            int frameRate = videoConfig.RecordFrameRate;

            switch (FileFormat)
            {
                case FileFormats.WMV:
                    encoder = new WMVEncoder(inputType, width, height, frameRate);
                    break;
                case FileFormats.mp4:
                    encoder = new H264Encoder(inputType, width, height, frameRate, videoConfig.HardwareAcceleration);
                    break;
            }

            encoder.Output = CommitEncoderSample;
        }

        private HResult CommitEncoderSample(IMFSample sample)
        {
            CommitSample(sample, sample.GetSampleTime());
            return HResult.S_OK;
        }

        public static int GetWidth(IMFMediaType outputMediaType, int targetHeight)
        {
            int frameWidth, frameHeight;

            HResult hr = MFExtern.MFGetAttributeSize(outputMediaType, MFAttributesClsid.MF_MT_FRAME_SIZE, out frameWidth, out frameHeight);
            MFError.ThrowExceptionForHR(hr);

            double[] validAspects = new double[] { 4.0 / 3.0, 16.0 / 9.0 };

            double thisAspect = frameWidth / (double)frameHeight;
            thisAspect = validAspects.OrderBy(n => Math.Abs(n - thisAspect)).First();

            int width = (int)(thisAspect * targetHeight);
            width /= 10;
            width *= 10;

            return width;
        }

        public static IEnumerable<Guid> RecordingSubTypes()
        {
            return new Guid[]
            {
                MFMediaType.NV12,
                MFMediaType.YUY2,
                MFMediaType.IYUV,
                MFMediaType.YV12,
                MFMediaType.I420,
                MFMediaType.MJPG,
                MFMediaType.H264,
            };
        }
    }
}
