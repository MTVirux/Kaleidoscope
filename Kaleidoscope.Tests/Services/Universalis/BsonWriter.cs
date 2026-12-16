using System.Text;

namespace Kaleidoscope.Tests.Services.Universalis;

/// <summary>Tiny BSON document builder for tests (little-endian, as BSON requires).</summary>
internal sealed class BsonDoc
{
    private readonly List<(byte Type, string Name, byte[] Value)> _elements = new();

    public BsonDoc String(string name, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var buf = new List<byte>();
        buf.AddRange(BitConverter.GetBytes(bytes.Length + 1));
        buf.AddRange(bytes);
        buf.Add(0);
        return Add(0x02, name, buf.ToArray());
    }

    public BsonDoc Int32(string name, int value) => Add(0x10, name, BitConverter.GetBytes(value));
    public BsonDoc Int64(string name, long value) => Add(0x12, name, BitConverter.GetBytes(value));
    public BsonDoc Double(string name, double value) => Add(0x01, name, BitConverter.GetBytes(value));
    public BsonDoc Bool(string name, bool value) => Add(0x08, name, new[] { value ? (byte)1 : (byte)0 });
    public BsonDoc Null(string name) => Add(0x0A, name, System.Array.Empty<byte>());
    public BsonDoc ObjectId(string name) => Add(0x07, name, new byte[12]);
    public BsonDoc DateTime(string name, long millis) => Add(0x09, name, BitConverter.GetBytes(millis));

    public BsonDoc Binary(string name, byte[] data)
    {
        var buf = new List<byte>();
        buf.AddRange(BitConverter.GetBytes(data.Length));
        buf.Add(0); // generic subtype
        buf.AddRange(data);
        return Add(0x05, name, buf.ToArray());
    }

    public BsonDoc Document(string name, BsonDoc doc) => Add(0x03, name, doc.ToBytes());

    public BsonDoc Array(string name, params BsonDoc[] items)
    {
        var arr = new BsonDoc();
        for (var i = 0; i < items.Length; i++)
            arr.Document(i.ToString(), items[i]);
        return Add(0x04, name, arr.ToBytes());
    }

    public BsonDoc Raw(byte type, string name, byte[] value) => Add(type, name, value);

    private BsonDoc Add(byte type, string name, byte[] value)
    {
        _elements.Add((type, name, value));
        return this;
    }

    public byte[] ToBytes()
    {
        var body = new List<byte>();
        foreach (var (type, name, value) in _elements)
        {
            body.Add(type);
            body.AddRange(Encoding.UTF8.GetBytes(name));
            body.Add(0);
            body.AddRange(value);
        }
        body.Add(0);

        var doc = new List<byte>(body.Count + 4);
        doc.AddRange(BitConverter.GetBytes(body.Count + 4));
        doc.AddRange(body);
        return doc.ToArray();
    }
}
