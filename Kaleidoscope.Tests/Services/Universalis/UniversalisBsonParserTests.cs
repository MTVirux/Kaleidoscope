using Kaleidoscope.Models.Universalis;
using Kaleidoscope.Services.Universalis;
using Xunit;

namespace Kaleidoscope.Tests.Services.Universalis;

public class UniversalisBsonParserTests
{
    private static readonly DateTime Received = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static BsonDoc Listing(int price, int qty, bool hq, string retainer, string world = "Gilgamesh")
        => new BsonDoc()
            .String("listingID", "abc123")
            .Bool("hq", hq)
            .Int32("pricePerUnit", price)
            .Int32("quantity", qty)
            .String("retainerName", retainer)
            .Int32("retainerCity", 1)
            .Int64("lastReviewTime", 1_765_000_000)
            .Int32("total", price * qty)
            .String("worldName", world);

    private static BsonDoc Sale(int price, int qty, string buyer, bool mannequin = false)
        => new BsonDoc()
            .Bool("hq", false)
            .Int32("pricePerUnit", price)
            .Int32("quantity", qty)
            .Int64("timestamp", 1_765_000_000)
            .Bool("onMannequin", mannequin)
            .String("buyerName", buyer)
            .Int32("total", price * qty)
            .String("worldName", "Sargatanas");

    private static byte[] ListingsAdd(params BsonDoc[] listings)
        => new BsonDoc()
            .String("event", UniversalisSocketEvents.ListingsAdd)
            .Int32("item", 5057)
            .Int32("world", 63)
            .Array("listings", listings)
            .ToBytes();

    // ---- event type ----

    [Fact]
    public void ParseEventType_ReadsTheEventField()
        => Assert.Equal("listings/add", UniversalisBsonParser.ParseEventType(ListingsAdd(Listing(100, 1, false, "R"))));

    [Fact]
    public void ParseEventType_EventAfterOtherFields_SkipsThem()
    {
        var bytes = new BsonDoc()
            .Int32("item", 5057)
            .Double("ratio", 0.5)
            .ObjectId("_id")
            .DateTime("at", 1)
            .Binary("blob", new byte[] { 1, 2, 3 })
            .Null("nothing")
            .Bool("flag", true)
            .Int64("big", long.MaxValue)
            .Document("meta", new BsonDoc().String("event", "nested-is-ignored"))
            .Array("list", new BsonDoc().Int32("x", 1))
            .String("event", "sales/add")
            .ToBytes();

        Assert.Equal("sales/add", UniversalisBsonParser.ParseEventType(bytes));
    }

    [Fact]
    public void ParseEventType_NoEventOrWrongType_IsNull()
    {
        Assert.Null(UniversalisBsonParser.ParseEventType(new BsonDoc().Int32("item", 1).ToBytes()));
        Assert.Null(UniversalisBsonParser.ParseEventType(new BsonDoc().Int32("event", 1).ToBytes()));
        Assert.Null(UniversalisBsonParser.ParseEventType(new BsonDoc().ToBytes()));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 5, 0, 0, 0 })]
    public void ParseEventType_TooShort_IsNull(byte[] data)
        => Assert.Null(UniversalisBsonParser.ParseEventType(data));

    [Fact]
    public void ParseEventType_UnknownElementTypeBeforeEvent_IsNull()
    {
        var bytes = new BsonDoc().Raw(0x7F, "mystery", new byte[] { 1, 2 }).String("event", "listings/add").ToBytes();
        Assert.Null(UniversalisBsonParser.ParseEventType(bytes));
    }

    // ---- feed entries ----

    [Fact]
    public void ParseFeedEntries_ListingsAdd_OneEntryPerListing()
    {
        var bytes = ListingsAdd(Listing(1200, 3, true, "Shopkeep"), Listing(999, 99, false, "Other", "Jenova"));

        var entries = UniversalisBsonParser.ParseFeedEntries(bytes, UniversalisSocketEvents.ListingsAdd, Received);

        Assert.Equal(2, entries.Count);
        var first = entries[0];
        Assert.Equal("Listing Added", first.EventType);
        Assert.Equal(Received, first.ReceivedAt);
        Assert.Equal(5057, first.ItemId);
        Assert.Equal(63, first.WorldId);
        Assert.Equal("Gilgamesh", first.WorldName);
        Assert.Equal(1200, first.PricePerUnit);
        Assert.Equal(3, first.Quantity);
        Assert.True(first.IsHq);
        Assert.Equal(3600, first.Total);
        Assert.Equal("Shopkeep", first.RetainerName);
        Assert.Equal("abc123", first.ListingId);
        Assert.Equal(Received, first.SaleTime);
        Assert.Null(first.BuyerName);
        Assert.False(first.OnMannequin);

        Assert.Equal("Jenova", entries[1].WorldName);
        Assert.False(entries[1].IsHq);
    }

    [Fact]
    public void ParseFeedEntries_ListingsRemove_IsLabelledRemoved()
    {
        var bytes = new BsonDoc()
            .String("event", UniversalisSocketEvents.ListingsRemove)
            .Int32("item", 1)
            .Int32("world", 2)
            .Array("listings", Listing(10, 1, false, "R"))
            .ToBytes();

        var entry = Assert.Single(UniversalisBsonParser.ParseFeedEntries(bytes, UniversalisSocketEvents.ListingsRemove, Received));
        Assert.Equal("Listing Removed", entry.EventType);
    }

    [Fact]
    public void ParseFeedEntries_SalesAdd_ReadsBuyerAndMannequin()
    {
        var bytes = new BsonDoc()
            .String("event", UniversalisSocketEvents.SalesAdd)
            .Int32("item", 44000)
            .Int32("world", 99)
            .Array("sales", Sale(50_000, 1, "Buyer One", mannequin: true), Sale(40_000, 2, "Buyer Two"))
            .ToBytes();

        var entries = UniversalisBsonParser.ParseFeedEntries(bytes, UniversalisSocketEvents.SalesAdd, Received);

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal("Sale", e.EventType));
        Assert.Equal("Buyer One", entries[0].BuyerName);
        Assert.True(entries[0].OnMannequin);
        Assert.Null(entries[0].RetainerName);
        Assert.Null(entries[0].ListingId);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_765_000_000), entries[0].SaleTime);
        Assert.Equal(80_000, entries[1].Total);
        Assert.False(entries[1].OnMannequin);
    }

    [Fact]
    public void ParseFeedEntries_SalesMessageWithoutSalesArray_IsEmpty()
    {
        // A sales/add message carrying "listings" instead of "sales" yields nothing.
        var entries = UniversalisBsonParser.ParseFeedEntries(ListingsAdd(Listing(1, 1, false, "R")), UniversalisSocketEvents.SalesAdd, Received);
        Assert.Empty(entries);
    }

    [Fact]
    public void ParseFeedEntries_UnknownEvent_IsEmpty()
        => Assert.Empty(UniversalisBsonParser.ParseFeedEntries(ListingsAdd(Listing(1, 1, false, "R")), "item/remove", Received));

    [Fact]
    public void ParseFeedEntries_EmptyListings_IsEmpty()
        => Assert.Empty(UniversalisBsonParser.ParseFeedEntries(ListingsAdd(), UniversalisSocketEvents.ListingsAdd, Received));

    [Fact]
    public void ParseFeedEntries_NonDocumentArrayElements_AreIgnored()
    {
        var listings = new BsonDoc().Int32("0", 5).Raw(0x03, "1", Listing(7, 1, false, "R").ToBytes());
        var bytes = new BsonDoc()
            .String("event", UniversalisSocketEvents.ListingsAdd)
            .Int32("item", 1)
            .Raw(0x04, "listings", listings.ToBytes())
            .ToBytes();

        var entry = Assert.Single(UniversalisBsonParser.ParseFeedEntries(bytes, UniversalisSocketEvents.ListingsAdd, Received));
        Assert.Equal(7, entry.PricePerUnit);
    }

    [Fact]
    public void ParseFeedEntries_NumericFieldsInOtherEncodings_AreConverted()
    {
        var listing = new BsonDoc()
            .Int64("pricePerUnit", 2_500)
            .Double("quantity", 4.0)
            .Int64("total", 5_000_000_000)      // larger than int: clamped, never wraps negative
            .Bool("hq", true);
        var bytes = new BsonDoc()
            .String("event", UniversalisSocketEvents.ListingsAdd)
            .Int64("item", 5057)
            .Double("world", 63)
            .Array("listings", listing)
            .ToBytes();

        var entry = Assert.Single(UniversalisBsonParser.ParseFeedEntries(bytes, UniversalisSocketEvents.ListingsAdd, Received));

        Assert.Equal(5057, entry.ItemId);
        Assert.Equal(63, entry.WorldId);
        Assert.Equal(2_500, entry.PricePerUnit);
        Assert.Equal(4, entry.Quantity);
        Assert.Equal(int.MaxValue, entry.Total);
        Assert.Null(entry.WorldName);
        Assert.Null(entry.RetainerName);
    }

    [Fact]
    public void GetString_NumericIds_AreReadAsInvariantStrings()
    {
        var dict = new Dictionary<string, object?> { ["i"] = 42, ["l"] = 1234567890123L, ["d"] = 1.5 };

        Assert.Equal("42", UniversalisBsonParser.GetString(dict, "i"));
        Assert.Equal("1234567890123", UniversalisBsonParser.GetString(dict, "l"));
        Assert.Equal("1.5", UniversalisBsonParser.GetString(dict, "d"));
    }

    // ---- sale time ----

    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void GetSaleTime_UnixSeconds()
    {
        var at = Now.AddHours(-1);
        var seconds = (long)(at - DateTime.UnixEpoch).TotalSeconds;
        Assert.Equal(at, UniversalisBsonParser.GetSaleTime(new() { ["timestamp"] = seconds }, Now));
        Assert.Equal(at, UniversalisBsonParser.GetSaleTime(new() { ["timestamp"] = (int)seconds }, Now));
        Assert.Equal(at, UniversalisBsonParser.GetSaleTime(new() { ["timestamp"] = (double)seconds }, Now));
    }

    [Fact]
    public void GetSaleTime_UnixMilliseconds()
    {
        var at = Now.AddMinutes(-5);
        var ms = (long)(at - DateTime.UnixEpoch).TotalMilliseconds;
        Assert.Equal(at, UniversalisBsonParser.GetSaleTime(new() { ["timestamp"] = ms }, Now));
    }

    [Fact]
    public void GetSaleTime_BsonDateTime()
    {
        var at = Now.AddDays(-2);
        var bytes = new BsonDoc().DateTime("timestamp", (long)(at - DateTime.UnixEpoch).TotalMilliseconds).ToBytes();

        var parsed = UniversalisBsonParser.ParseDocument(bytes)!;

        Assert.Equal(at, Assert.IsType<DateTime>(parsed["timestamp"]));
        Assert.Equal(at, UniversalisBsonParser.GetSaleTime(parsed, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("yesterday")]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(long.MaxValue)]
    [InlineData(double.NaN)]
    public void GetSaleTime_MissingOrInvalid_FallsBackToNow(object? timestamp)
    {
        var sale = new Dictionary<string, object?>();
        if (timestamp != null) sale["timestamp"] = timestamp;
        Assert.Equal(Now, UniversalisBsonParser.GetSaleTime(sale, Now));
    }

    [Fact]
    public void GetSaleTime_InTheFuture_IsCappedAtNow()
    {
        var future = (long)(Now.AddHours(3) - DateTime.UnixEpoch).TotalSeconds;
        Assert.Equal(Now, UniversalisBsonParser.GetSaleTime(new() { ["timestamp"] = future }, Now));
    }

    // ---- robustness ----

    [Fact]
    public void TruncatedMessages_NeverThrow()
    {
        var full = ListingsAdd(Listing(1200, 3, true, "Shopkeep"), Listing(999, 99, false, "Other"));

        for (var length = 0; length <= full.Length; length++)
        {
            var cut = full.AsSpan(0, length).ToArray();
            var ex = Record.Exception(() =>
            {
                UniversalisBsonParser.ParseEventType(cut);
                UniversalisBsonParser.ParseDocument(cut);
                UniversalisBsonParser.ParseFeedEntries(cut, UniversalisSocketEvents.ListingsAdd, Received);
            });
            Assert.Null(ex);
        }
    }

    [Fact]
    public void CorruptedLengthFields_NeverThrow()
    {
        var full = ListingsAdd(Listing(1200, 3, true, "Shopkeep"));
        var corruptions = new[] { int.MaxValue, int.MinValue, -1, 0, 1, full.Length * 2 };

        // Overwrite every 4-byte window with each bad length; whatever it hits must not throw.
        for (var offset = 0; offset + 4 <= full.Length; offset++)
        {
            foreach (var bad in corruptions)
            {
                var copy = (byte[])full.Clone();
                BitConverter.GetBytes(bad).CopyTo(copy, offset);
                var ex = Record.Exception(() =>
                {
                    UniversalisBsonParser.ParseEventType(copy);
                    UniversalisBsonParser.ParseFeedEntries(copy, UniversalisSocketEvents.ListingsAdd, Received);
                });
                Assert.Null(ex);
            }
        }
    }

    [Fact]
    public void RandomBytes_NeverThrow()
    {
        var rng = new Random(1234);
        for (var i = 0; i < 2000; i++)
        {
            var data = new byte[rng.Next(0, 200)];
            rng.NextBytes(data);
            var ex = Record.Exception(() =>
            {
                UniversalisBsonParser.ParseEventType(data);
                UniversalisBsonParser.ParseFeedEntries(data, UniversalisSocketEvents.SalesAdd, Received);
            });
            Assert.Null(ex);
        }
    }

    [Fact]
    public void DeeplyNestedDocument_StopsAtTheDepthLimit()
    {
        var doc = new BsonDoc().Int32("leaf", 1);
        for (var i = 0; i < 500; i++)
            doc = new BsonDoc().Document("d", doc);

        var parsed = UniversalisBsonParser.ParseDocument(doc.ToBytes());

        Assert.NotNull(parsed);
        var depth = 0;
        object? current = parsed;
        while (current is Dictionary<string, object?> d && d.TryGetValue("d", out var next))
        {
            current = next;
            depth++;
        }
        Assert.True(depth <= UniversalisBsonParser.MaxDepth + 1);
    }

    [Fact]
    public void ParseDocument_ReadsEveryKeptType()
    {
        var bytes = new BsonDoc()
            .String("s", "héllo")
            .Int32("i", -5)
            .Int64("l", 1L << 40)
            .Double("d", 1.5)
            .Bool("b", true)
            .Null("n")
            .ObjectId("skipped")
            .Document("doc", new BsonDoc().String("inner", "x"))
            .ToBytes();

        var parsed = UniversalisBsonParser.ParseDocument(bytes)!;

        Assert.Equal("héllo", parsed["s"]);
        Assert.Equal(-5, parsed["i"]);
        Assert.Equal(1L << 40, parsed["l"]);
        Assert.Equal(1.5, parsed["d"]);
        Assert.True(Assert.IsType<bool>(parsed["b"]));
        Assert.Null(parsed["n"]);
        Assert.Null(parsed["skipped"]);
        Assert.Equal("x", Assert.IsType<Dictionary<string, object?>>(parsed["doc"])["inner"]);
    }

    [Fact]
    public void FieldGetters_MissingOrWrongType_ReturnDefaults()
    {
        var dict = new Dictionary<string, object?> { ["s"] = "text", ["n"] = 5 };

        Assert.Equal(0, UniversalisBsonParser.GetInt(dict, "missing"));
        Assert.Equal(0, UniversalisBsonParser.GetInt(dict, "s"));
        Assert.Equal(0, UniversalisBsonParser.GetInt(null, "n"));
        Assert.Null(UniversalisBsonParser.GetString(dict, "missing"));
        Assert.Null(UniversalisBsonParser.GetString(new Dictionary<string, object?> { ["b"] = true }, "b"));
        Assert.False(UniversalisBsonParser.GetBool(dict, "n"));
        Assert.Null(UniversalisBsonParser.GetDocumentArray(dict, "s"));
        Assert.Equal(0, UniversalisBsonParser.GetInt(new Dictionary<string, object?> { ["x"] = double.NaN }, "x"));
    }

    // ---- outgoing messages ----

    [Theory]
    [InlineData("subscribe", "listings/add{world=63}")]
    [InlineData("unsubscribe", "sales/add")]
    [InlineData("subscribe", "")]
    public void CreateMessage_IsAValidDocumentThatRoundTrips(string eventType, string channel)
    {
        var bytes = UniversalisBsonParser.CreateMessage(eventType, channel);

        Assert.Equal(bytes.Length, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(0, bytes[^1]);
        Assert.Equal(eventType, UniversalisBsonParser.ParseEventType(bytes));
        var parsed = UniversalisBsonParser.ParseDocument(bytes)!;
        Assert.Equal(eventType, parsed["event"]);
        Assert.Equal(channel, parsed["channel"]);
    }

    [Fact]
    public void CreateMessage_MatchesAnIndependentEncoder()
    {
        var expected = new BsonDoc().String("event", "subscribe").String("channel", "listings/add").ToBytes();
        Assert.Equal(expected, UniversalisBsonParser.CreateMessage("subscribe", "listings/add"));
    }
}
