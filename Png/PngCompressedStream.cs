namespace Mash.GUI.MNXArchiver.Plugins.Image.Apng;

/// <summary>Reads IDAT/fdAT slices without copying the host-owned encoded image.</summary>
internal sealed unsafe class PngCompressedStream : Stream {
    private readonly byte* _source;
    private readonly PngFrame _frame;
    private int _sliceIndex;
    private int _sliceOffset;
    private long _position;
    internal PngCompressedStream(byte* source, PngFrame frame) {
        _source = source;
        _frame = frame;
        }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _frame.CompressedLength;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) {
        return Read(buffer.AsSpan(offset, count));
        }
    public override int Read(Span<byte> destination) {
        int copied = 0;
        while (copied < destination.Length && _sliceIndex < _frame.Data.Count) {
            PngDataSlice slice = _frame.Data[_sliceIndex];
            int count = Math.Min(slice.Length - _sliceOffset, destination.Length - copied);
            new ReadOnlySpan<byte>(_source + slice.Offset + _sliceOffset, count).CopyTo(destination.Slice(copied));
            copied += count;
            _sliceOffset += count;
            if (_sliceOffset == slice.Length) {
                _sliceIndex++;
                _sliceOffset = 0;
                }
            }
        _position += copied;
        return copied;
        }
    internal byte ByteAt(long position) {
        foreach (PngDataSlice slice in _frame.Data) {
            if (position < slice.Length) {
                return _source[slice.Offset + position];
                }
            position -= slice.Length;
            }
        throw new EndOfStreamException();
        }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
