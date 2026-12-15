// Copyright (c) 2026 ArborXR. All rights reserved.
// PlayMode tests for TrackObject (SDK-48): when a sample is recorded.
// Each test calls RecordLocation directly, so nothing waits on the tracking period.
using System.Collections.Generic;
using AbxrLib.Runtime;
using AbxrLib.Runtime.Services.Telemetry;
using AbxrLib.Runtime.Types;
using NUnit.Framework;
using UnityEngine;

[TestFixture]
public class TrackObjectTests : AbxrPlayModeTestBase
{
    private const string Name = "[Test] Tracked";
    private GameObject _tracked;
    private TrackObject _trackObject;

    private static int Samples =>
        (AbxrSubsystem.Instance?.GetPendingTelemetryForTesting() ?? new List<TelemetryPayload>())
            .FindAll(t => t.name == Name + " Position").Count;

    [SetUp]
    public void SetUp()
    {
        if (AbxrSubsystem.Instance?.GetTransportForTesting()?.IsServiceTransport == true)
            Assert.Ignore("These tests inspect the telemetry queue, which needs the REST transport.");

        _tracked = new GameObject(Name);
        _tracked.transform.SetPositionAndRotation(new Vector3(1f, 2f, 3f), Quaternion.Euler(0f, 30f, 0f));
        _trackObject = _tracked.AddComponent<TrackObject>();
        _trackObject.RecordLocation();
        Assert.AreEqual(1, Samples, "The first call records where the object starts.");
    }

    [TearDown]
    public void TearDown() => Object.DestroyImmediate(_tracked);

    [Test]
    public void RotationOnlyChange_IsRecorded()
    {
        _tracked.transform.rotation = Quaternion.Euler(0f, 60f, 0f);
        _trackObject.RecordLocation();
        Assert.AreEqual(2, Samples);
    }

    [Test]
    public void PositionOnlyChange_IsRecorded()
    {
        _tracked.transform.position = new Vector3(4f, 2f, 3f);
        _trackObject.RecordLocation();
        Assert.AreEqual(2, Samples);
    }

    [Test]
    public void NoChange_RecordsNothing()
    {
        _trackObject.RecordLocation();
        Assert.AreEqual(1, Samples);
    }
}
