using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Api.Telemetry;

namespace Protostar.Registry.Tests.Telemetry;

/// <summary>The relay's stamp: the caller's ids on every resource, the sender's own values for those keys gone, everything else untouched.</summary>
/// <remarks>
/// The protobuf requests are built and read here with a few lines of wire format of the tests' own, from the OTLP field numbers
/// (<c>ExportTraceServiceRequest.resource_spans = 1</c>, <c>ResourceSpans.resource = 1</c>, <c>scope_spans = 2</c>,
/// <c>Resource.attributes = 1</c>, <c>KeyValue.key = 1</c>, <c>value = 2</c>, <c>AnyValue.string_value = 1</c>).
/// </remarks>
public sealed class OtlpResourceStampTests
{
    private const string Owner = "protostar.owner.id";
    private const string Machine = "protostar.machine.id";

    private static readonly KeyValuePair<string, string?>[] Stamps = [new(Owner, "user-1"), new(Machine, "machine-1")];

    [Fact]
    public void Protobuf_resources_get_the_stamps_in_place_of_the_senders_values_and_keep_their_own_attributes()
    {
        var scopeSpans = Message(Bytes(1, Message(Bytes(1, "scope"))), Bytes(2, Message(Bytes(5, "span-name"))));
        var request = Message(
            Bytes(1, ResourceSpans(Resource(("service.name", "protostar-cli"), (Owner, "forged"), (Machine, "forged-too")), scopeSpans)),
            Bytes(1, ResourceSpans(Resource(("service.name", "other")), scopeSpans)));

        Assert.True(OtlpResourceStamp.TryStampProtobuf(request, Stamps, out var stamped, out var resources));

        Assert.Equal(2, resources);
        var groups = Fields(stamped).Where(f => f.Field == 1).ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal(Expected(("service.name", "protostar-cli"), (Owner, "user-1"), (Machine, "machine-1")), Attributes(groups[0].Payload));
        Assert.Equal(Expected(("service.name", "other"), (Owner, "user-1"), (Machine, "machine-1")), Attributes(groups[1].Payload));
        Assert.All(groups, g => Assert.Equal(scopeSpans, Fields(g.Payload).Single(f => f.Field == 2).Payload));
    }

    [Fact]
    public void A_stamp_without_a_value_only_removes_the_senders_attribute()
    {
        var request = Message(Bytes(1, ResourceSpans(Resource((Machine, "forged")), [])));

        Assert.True(OtlpResourceStamp.TryStampProtobuf(request, [new(Owner, "user-1"), new(Machine, null)], out var stamped, out _));

        Assert.Equal(Expected((Owner, "user-1")), Attributes(Fields(stamped).Single().Payload));
    }

    [Fact]
    public void A_resource_group_without_a_resource_gets_one()
    {
        var request = Message(Bytes(1, Message(Bytes(2, Message(Bytes(1, Message(Bytes(1, "scope"))))))));

        Assert.True(OtlpResourceStamp.TryStampProtobuf(request, Stamps, out var stamped, out var resources));

        Assert.Equal(1, resources);
        Assert.Equal(Expected((Owner, "user-1"), (Machine, "machine-1")), Attributes(Fields(stamped).Single().Payload));
    }

    [Fact]
    public void An_empty_request_stays_empty()
    {
        Assert.True(OtlpResourceStamp.TryStampProtobuf([], Stamps, out var stamped, out var resources));
        Assert.Empty(stamped);
        Assert.Equal(0, resources);
    }

    [Theory]
    [InlineData(new byte[] { 0x0A, 0x05, 0x01 })]          // a length past the end
    [InlineData(new byte[] { 0x0A })]                      // a tag with no length
    [InlineData(new byte[] { 0x0B, 0x0C })]                // a group, which OTLP never uses
    [InlineData(new byte[] { 0x00, 0x01 })]                // field number 0
    [InlineData(new byte[] { 0x0A, 0x02, 0x0A, 0x09 })]    // a resource whose length runs past its group
    public void Malformed_protobuf_is_refused(byte[] request) =>
        Assert.False(OtlpResourceStamp.TryStampProtobuf(request, Stamps, out _, out _));

    [Fact]
    public void Json_resources_get_the_stamps_in_place_of_the_senders_values()
    {
        var request = """
            {"resourceLogs":[
              {"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"protostar-cli"}},{"key":"protostar.owner.id","value":{"stringValue":"forged"}}]},
               "scopeLogs":[{"logRecords":[{"body":{"stringValue":"hello"}}]}]},
              {"scopeLogs":[]}
            ]}
            """;

        Assert.True(OtlpResourceStamp.TryStampJson(Encoding.UTF8.GetBytes(request), "resourceLogs", Stamps, out var stamped, out var resources));

        Assert.Equal(2, resources);
        var groups = JsonNode.Parse(stamped)!["resourceLogs"]!.AsArray();
        Assert.Equal(Expected(("service.name", "protostar-cli"), (Owner, "user-1"), (Machine, "machine-1")), JsonAttributes(groups[0]!));
        Assert.Equal(Expected((Owner, "user-1"), (Machine, "machine-1")), JsonAttributes(groups[1]!));
        Assert.Equal("hello", groups[0]!["scopeLogs"]![0]!["logRecords"]![0]!["body"]!["stringValue"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"resourceSpans":{}}""")]
    [InlineData("""{"resourceSpans":[1]}""")]
    [InlineData("""{"resourceSpans":[{"resource":[]}]}""")]
    public void Json_that_is_not_an_export_request_is_refused(string request) =>
        Assert.False(OtlpResourceStamp.TryStampJson(Encoding.UTF8.GetBytes(request), "resourceSpans", Stamps, out _, out _));

    private static List<(string, string)> Expected(params (string, string)[] attributes) => [.. attributes];

    // ---- the tests' own wire format ------------------------------------------------------------------------------

    private static byte[] ResourceSpans(byte[] resource, byte[] scopeSpans) =>
        scopeSpans.Length == 0 ? Message(Bytes(1, resource)) : Message(Bytes(1, resource), Bytes(2, scopeSpans));

    private static byte[] Resource(params (string Key, string Value)[] attributes) =>
        Message(attributes.Select(a => Bytes(1, Message(Bytes(1, a.Key), Bytes(2, Message(Bytes(1, a.Value)))))).ToArray());

    private static byte[] Message(params byte[][] fields) => fields.SelectMany(f => f).ToArray();

    private static byte[] Bytes(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    private static byte[] Bytes(int field, byte[] payload) => [.. Varint((ulong)(field << 3 | 2)), .. Varint((ulong)payload.Length), .. payload];

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }

    // The length-delimited fields of a message; the tests build nothing else.
    private static List<(int Field, byte[] Payload)> Fields(byte[] message)
    {
        var fields = new List<(int, byte[])>();
        var position = 0;
        while (position < message.Length)
        {
            var tag = ReadVarint(message, ref position);
            Assert.Equal(2UL, tag & 7);
            var length = (int)ReadVarint(message, ref position);
            fields.Add(((int)(tag >> 3), message[position..(position + length)]));
            position += length;
        }

        return fields;
    }

    private static ulong ReadVarint(byte[] data, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;
        }
    }

    // A ResourceSpans' resource's attributes, as (key, string value), in order.
    private static List<(string, string)> Attributes(byte[] group)
    {
        var resources = Fields(group).Where(f => f.Field == 1).ToList();
        Assert.Single(resources);
        return Fields(resources[0].Payload).Where(f => f.Field == 1).Select(kv =>
        {
            var parts = Fields(kv.Payload);
            var key = Encoding.UTF8.GetString(parts.Single(p => p.Field == 1).Payload);
            var value = Encoding.UTF8.GetString(Fields(parts.Single(p => p.Field == 2).Payload).Single(p => p.Field == 1).Payload);
            return (key, value);
        }).ToList();
    }

    private static List<(string, string)> JsonAttributes(JsonNode group) =>
        group["resource"]!["attributes"]!.AsArray()
            .Select(a => (a!["key"]!.GetValue<string>(), a["value"]!["stringValue"]!.GetValue<string>()))
            .ToList();
}
