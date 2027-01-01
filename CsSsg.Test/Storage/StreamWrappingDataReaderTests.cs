using System.Collections;
using System.Data.Common;

using CsSsg.Src.Storage;

namespace CsSsg.Test.Storage;

public class StreamWrappingDataReaderTests
{
    [Fact]
    public async Task Stream_DelegatesReadsAndSeekingAndDisposesInnerAndReader()
    {
        var data = new byte[] { 1, 2, 3, 4 };
        var inner = new MemoryStream(data);
        var reader = new StubDataReader();
        var stream = new StreamWrappingDataReader(inner, reader);
        var token = TestContext.Current.CancellationToken;

        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(data.Length, stream.Length);
        stream.Position = 1;
        Assert.Equal(1, stream.Position);
        Assert.Equal(0, stream.Seek(0, SeekOrigin.Begin));

        Span<byte> span = stackalloc byte[2];
        Assert.Equal(2, stream.Read(span));
        Assert.Equal(data[..2], span.ToArray());

        stream.Position = 0;
        var buffer = new byte[2];
        Assert.Equal(2, stream.Read(buffer, 0, 2));
        Assert.Equal(data[..2], buffer);

        stream.Position = 0;
        Assert.Equal(2, await stream.ReadAsync(buffer, 0, 2, token));
        Assert.Equal(data[..2], buffer);

        stream.Position = 0;
        var memory = new byte[2].AsMemory();
        Assert.Equal(2, await stream.ReadAsync(memory, token));
        Assert.Equal(data[..2], memory.ToArray());

        stream.Position = 0;
        await using var destination = new MemoryStream();
        await stream.CopyToAsync(destination, token);
        Assert.Equal(data, destination.ToArray());

        Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        Assert.Throws<NotSupportedException>(() => stream.Write(buffer, 0, 1));
        Assert.Throws<NotSupportedException>(() => stream.Flush());
        await Assert.ThrowsAsync<NotSupportedException>(
            () => stream.WriteAsync(buffer, 0, 1, token));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => stream.WriteAsync(new byte[1].AsMemory(), token).AsTask());

        stream.Dispose();
        Assert.True(reader.Disposed);
        Assert.False(inner.CanRead);
    }

    [Fact]
    public async Task Stream_DisposeAsyncDisposesInnerAndReader()
    {
        var inner = new MemoryStream([1, 2, 3]);
        var reader = new StubDataReader();
        var stream = new StreamWrappingDataReader(inner, reader);

        await stream.DisposeAsync();

        Assert.True(reader.DisposedAsync);
        Assert.False(inner.CanRead);
    }

    private sealed class StubDataReader : DbDataReader
    {
        public bool Disposed { get; private set; }
        public bool DisposedAsync { get; private set; }

        public override int FieldCount => 0;
        public override int VisibleFieldCount => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();

        public override bool Read() => throw new NotSupportedException();
        public override bool NextResult() => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => throw new NotSupportedException();
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override object GetValue(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override bool IsDBNull(int ordinal) => throw new NotSupportedException();

        public override void Close()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposed = true;
        }

        public override ValueTask DisposeAsync()
        {
            DisposedAsync = true;
            return default;
        }
    }
}
