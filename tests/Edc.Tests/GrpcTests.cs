using EquipmentDataCollection.Contracts;
using EquipmentDataCollection.Core;
using EquipmentDataCollection.Server;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EquipmentDataCollection.Tests;

/// <summary>A real Kestrel server on loopback (HTTP/2) plus a real gRPC channel. No chamber: tests feed samples directly.</summary>
public sealed class ServerFixture : IAsyncLifetime
{
    public WebApplication App { get; private set; } = null!;
    public PlanRegistry Registry { get; private set; } = null!;
    public GrpcChannel Channel { get; private set; } = null!;

    public ServerOptions Options { get; init; } = new() { Port = 0, RunChamber = false };

    public async Task InitializeAsync()
    {
        App = ServerHost.Build(Options, Array.Empty<string>());
        await App.StartAsync();
        Registry = App.Services.GetRequiredService<PlanRegistry>();
        Channel = GrpcChannel.ForAddress(ServerHost.Address(App));
    }

    public async Task DisposeAsync()
    {
        Channel.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }

    public DataCollection.DataCollectionClient Client() => new(Channel);

    /// <summary>Block until the server has attached a stream to the plan (the RPC has really arrived).</summary>
    public async Task WaitForStreamAsync(string owner, string planId)
    {
        var plan = Registry.Get(owner, planId);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!plan.StreamAttached)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Stream for {planId} never attached.");
            await Task.Delay(5);
        }
    }

    public static Metadata As(string clientId) => new() { { DataCollectionService.ClientIdHeader, clientId } };
}

public class GrpcPlanLifecycleTests : IClassFixture<ServerFixture>
{
    private readonly ServerFixture _s;
    public GrpcPlanLifecycleTests(ServerFixture s) => _s = s;

    private static CreatePlanRequest Req(uint rate = 100, uint buffer = 100, params Sensor[] sensors)
    {
        var r = new CreatePlanRequest { SampleRateHz = rate, BufferSize = buffer };
        r.Sensors.AddRange(sensors.Length == 0 ? new[] { Sensor.Temperature } : sensors);
        return r;
    }

    [Fact]
    public async Task Plan_lifecycle_over_grpc()
    {
        var c = _s.Client();
        var h = ServerFixture.As("lifecycle");

        var created = await c.CreatePlanAsync(Req(100, 200, Sensor.Temperature, Sensor.Pressure), h);
        Assert.Equal(EquipmentDataCollection.Contracts.PlanState.Inactive, created.State);
        Assert.Equal(new[] { Sensor.Temperature, Sensor.Pressure }, created.Sensors);

        var active = await c.ActivatePlanAsync(new PlanRef { PlanId = created.PlanId }, h);
        Assert.Equal(EquipmentDataCollection.Contracts.PlanState.Active, active.State);

        var inactive = await c.DeactivatePlanAsync(new PlanRef { PlanId = created.PlanId }, h);
        Assert.Equal(EquipmentDataCollection.Contracts.PlanState.Inactive, inactive.State);

        var deleted = await c.DeletePlanAsync(new PlanRef { PlanId = created.PlanId }, h);
        Assert.NotNull(deleted.FinalCounters);

        var ex = await Assert.ThrowsAsync<RpcException>(async () => await c.GetPlanAsync(new PlanRef { PlanId = created.PlanId }, h));
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Invalid_plans_are_rejected_with_InvalidArgument()
    {
        var c = _s.Client();
        var h = ServerFixture.As("invalid");

        async Task AssertInvalid(CreatePlanRequest r)
        {
            var ex = await Assert.ThrowsAsync<RpcException>(async () => await c.CreatePlanAsync(r, h));
            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        }

        await AssertInvalid(Req(100, 100, (Sensor)99));                 // unknown sensor
        await AssertInvalid(Req(100, 100, Sensor.Unspecified));         // unspecified sensor
        await AssertInvalid(Req(0, 100));                                // zero rate
        await AssertInvalid(Req(5000, 100));                             // above the 1 kHz sensor rate
        await AssertInvalid(Req(100, 0));                                // zero buffer
        await AssertInvalid(new CreatePlanRequest { SampleRateHz = 10, BufferSize = 10 }); // no sensors
    }

    [Fact]
    public async Task Clients_cannot_reach_each_others_plans()
    {
        var c = _s.Client();
        var plan = await c.CreatePlanAsync(Req(), ServerFixture.As("owner"));

        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await c.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, ServerFixture.As("intruder")));
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Streaming_an_inactive_plan_is_FailedPrecondition()
    {
        var c = _s.Client();
        var h = ServerFixture.As("inactive-stream");
        var plan = await c.CreatePlanAsync(Req(), h);

        using var call = c.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, h);
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    }
}

public class GrpcStreamingTests : IClassFixture<ServerFixture>
{
    private readonly ServerFixture _s;
    public GrpcStreamingTests(ServerFixture s) => _s = s;

    private static async Task<List<TraceBatch>> ReadUntilFinal(AsyncServerStreamingCall<TraceBatch> call)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var batches = new List<TraceBatch>();
        while (await call.ResponseStream.MoveNext(cts.Token))
        {
            batches.Add(call.ResponseStream.Current);
            if (call.ResponseStream.Current.Final) break;
        }
        return batches;
    }

    [Fact]
    public async Task Samples_arrive_in_order_with_correct_sensor_ids_values_and_timestamps()
    {
        var c = _s.Client();
        var h = ServerFixture.As("ordered");

        var req = new CreatePlanRequest { SampleRateHz = 1000, BufferSize = 10_000 };
        req.Sensors.AddRange(new[] { Sensor.GasFlow, Sensor.Temperature });
        var plan = await c.CreatePlanAsync(req, h);
        await c.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h);

        using var call = c.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, h);
        var reading = ReadUntilFinal(call);
        await _s.WaitForStreamAsync("ordered", plan.PlanId);

        const int n = 5000;
        for (int from = 0; from < n; from += 10) _s.Registry.Dispatch(Synthetic.Block(from, 10));
        await c.DeactivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h); // stream drains, then ends

        var batches = await reading;
        var samples = batches.SelectMany(b => b.Samples).ToList();

        Assert.Equal(n, samples.Count);
        for (int i = 0; i < n; i++)
        {
            var s = samples[i];
            Assert.Equal((ulong)i, s.Sequence);
            Assert.Equal(Synthetic.Sample(i).TimestampNs, s.TimestampNs);
            Assert.Equal(2, s.Values.Count);
            Assert.Equal(Sensor.GasFlow, s.Values[0].Sensor);     // order follows the plan definition
            Assert.Equal(i * 4.0, s.Values[0].Value);
            Assert.Equal(Sensor.Temperature, s.Values[1].Sensor);
            Assert.Equal((double)i, s.Values[1].Value);
        }

        var last = batches[^1];
        Assert.True(last.Final);
        Assert.Equal((ulong)n, last.Counters.Produced);
        Assert.Equal((ulong)n, last.Counters.Delivered);
        Assert.Equal(0UL, last.Counters.DroppedOverflow);
    }

    [Fact]
    public async Task A_stalled_client_loses_the_oldest_samples_and_the_loss_is_reported()
    {
        var c = _s.Client();
        var h = ServerFixture.As("stalled");
        var req = new CreatePlanRequest { SampleRateHz = 1000, BufferSize = 100 };
        req.Sensors.Add(Sensor.Temperature);
        var plan = await c.CreatePlanAsync(req, h);
        await c.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h);

        // Nobody is streaming. Produce far more than the buffer holds.
        for (int from = 0; from < 1000; from += 10) _s.Registry.Dispatch(Synthetic.Block(from, 10));

        var info = await c.GetPlanAsync(new PlanRef { PlanId = plan.PlanId }, h);
        Assert.Equal(1000UL, info.Counters.Produced);
        Assert.Equal(900UL, info.Counters.DroppedOverflow);
        Assert.Equal(100UL, info.Counters.Pending);

        // The client finally connects: it gets the newest 100, and the sequence gap shows what it missed.
        using var call = c.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, h);
        var reading = ReadUntilFinal(call);
        await _s.WaitForStreamAsync("stalled", plan.PlanId);
        await c.DeactivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h);
        var batches = await reading;
        var samples = batches.SelectMany(b => b.Samples).ToList();

        Assert.Equal(100, samples.Count);
        Assert.Equal(900UL, samples[0].Sequence);
        Assert.Equal(999UL, samples[^1].Sequence);

        var f = batches[^1].Counters;
        Assert.Equal(f.Produced, f.Delivered + f.DroppedOverflow + f.DroppedUpstream + f.DroppedDiscarded + f.Pending);
    }

    [Fact]
    public async Task Two_concurrent_clients_each_get_only_their_own_plans_data()
    {
        var c = _s.Client();
        var ha = ServerFixture.As("client-a");
        var hb = ServerFixture.As("client-b");

        var ra = new CreatePlanRequest { SampleRateHz = 1000, BufferSize = 5000 };
        ra.Sensors.Add(Sensor.Temperature);
        var rb = new CreatePlanRequest { SampleRateHz = 100, BufferSize = 5000 };
        rb.Sensors.Add(Sensor.Pressure);
        var pa = await c.CreatePlanAsync(ra, ha);
        var pb = await c.CreatePlanAsync(rb, hb);
        await c.ActivatePlanAsync(new PlanRef { PlanId = pa.PlanId }, ha);
        await c.ActivatePlanAsync(new PlanRef { PlanId = pb.PlanId }, hb);

        using var callA = c.StreamTraces(new StreamTracesRequest { PlanId = pa.PlanId }, ha);
        using var callB = c.StreamTraces(new StreamTracesRequest { PlanId = pb.PlanId }, hb);
        var readA = ReadUntilFinal(callA);
        var readB = ReadUntilFinal(callB);
        await _s.WaitForStreamAsync("client-a", pa.PlanId);
        await _s.WaitForStreamAsync("client-b", pb.PlanId);

        for (int from = 0; from < 2000; from += 10) _s.Registry.Dispatch(Synthetic.Block(from, 10));
        await c.DeactivatePlanAsync(new PlanRef { PlanId = pa.PlanId }, ha);
        await c.DeactivatePlanAsync(new PlanRef { PlanId = pb.PlanId }, hb);

        var a = (await readA).SelectMany(b => b.Samples).ToList();
        var b = (await readB).SelectMany(x => x.Samples).ToList();
        Assert.Equal(2000, a.Count);
        Assert.Equal(200, b.Count);
        Assert.All(a, s => Assert.Equal(Sensor.Temperature, Assert.Single(s.Values).Sensor));
        Assert.All(b, s => Assert.Equal(Sensor.Pressure, Assert.Single(s.Values).Sensor));

        // A client cannot attach to the other's plan.
        using var steal = c.StreamTraces(new StreamTracesRequest { PlanId = pa.PlanId }, hb);
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await steal.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task A_second_stream_on_the_same_plan_is_rejected()
    {
        var c = _s.Client();
        var h = ServerFixture.As("double-stream");
        var req = new CreatePlanRequest { SampleRateHz = 100, BufferSize = 100 };
        req.Sensors.Add(Sensor.Temperature);
        var plan = await c.CreatePlanAsync(req, h);
        await c.ActivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h);

        using var first = c.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, h);
        var firstReading = ReadUntilFinal(first);
        await _s.WaitForStreamAsync("double-stream", plan.PlanId);

        using var second = c.StreamTraces(new StreamTracesRequest { PlanId = plan.PlanId }, h);
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await second.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.Aborted, ex.StatusCode);

        await c.DeactivatePlanAsync(new PlanRef { PlanId = plan.PlanId }, h);
        await firstReading;
    }
}
