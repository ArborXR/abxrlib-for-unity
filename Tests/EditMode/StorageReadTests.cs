// Copyright (c) 2026 ArborXR. All rights reserved.
// Which entry a storage read returns. lib-backend keeps a user's entry per device, so a user who saved on two headsets
// gets a row from each, oldest first: the read returns the newest, so the user's latest follows them between headsets.
using System.Collections.Generic;
using AbxrLib.Runtime.Services.Transport;
using NUnit.Framework;

public class StorageReadTests
{
    private static string Row(string timestamp, string value) =>
        "{\"timestamp\":" + (timestamp == null ? "null" : "\"" + timestamp + "\"") +
        ",\"keepPolicy\":\"keepLatest\",\"name\":\"progress\",\"scope\":\"user\",\"data\":[{\"level\":\"" + value + "\"}]}";

    private static string Level(List<Dictionary<string, string>> entry) => entry?[0]["level"];

    [Test]
    public void OneRow_IsReturned()
    {
        var entry = AbxrTransportRest.StorageEntryFrom("{\"data\":[" + Row("2026-12-08T14:04:46.950000", "1") + "]}");
        Assert.AreEqual("1", Level(entry));
    }

    [Test]
    public void RowsFromTwoHeadsets_TheNewestIsReturned()
    {
        // As lib-backend answers: the first device's row first, though the second device saved since.
        string body = "{\"data\":[" + Row("2026-12-08T14:04:46.950000", "managed") + "," + Row("2026-12-08T14:14:55.120000", "paired") + "]}";
        Assert.AreEqual("paired", Level(AbxrTransportRest.StorageEntryFrom(body)));
    }

    [Test]
    public void RowsInTheSameSecond_AreToldApartByTheirMilliseconds()
    {
        string body = "{\"data\":[" + Row("2026-12-08T14:04:46.950000", "later") + "," + Row("2026-12-08T14:04:46.100000", "earlier") + "]}";
        Assert.AreEqual("later", Level(AbxrTransportRest.StorageEntryFrom(body)));
    }

    [Test]
    public void TimesWithAnOffset_AreComparedInUtc()
    {
        // 09:30-05:00 is 14:30 UTC, after the 14:04 row.
        string body = "{\"data\":[" + Row("2026-12-08T14:04:46Z", "utc") + "," + Row("2026-12-08T09:30:00-05:00", "offset") + "]}";
        Assert.AreEqual("offset", Level(AbxrTransportRest.StorageEntryFrom(body)));
    }

    [Test]
    public void ARowWithoutATime_CountsAsOldest()
    {
        string body = "{\"data\":[" + Row(null, "no-time") + "," + Row("not a time", "bad-time") + "," + Row("2026-12-08T14:04:46", "timed") + "]}";
        Assert.AreEqual("timed", Level(AbxrTransportRest.StorageEntryFrom(body)));
    }

    [Test]
    public void RowsWithTheSameTime_TheFirstIsReturned()
    {
        string body = "{\"data\":[" + Row("2026-12-08T14:04:46", "first") + "," + Row("2026-12-08T14:04:46", "second") + "]}";
        Assert.AreEqual("first", Level(AbxrTransportRest.StorageEntryFrom(body)));
    }
}
