using EquipmentDataCollection.Contracts;
using EquipmentDataCollection.Core;
using Grpc.Core;

namespace EquipmentDataCollection.Server;

/// <summary>
/// gRPC front end for the plan registry. Clients identify themselves with the "x-client-id" header;
/// plans belong to the client that created them.
/// </summary>
public sealed class DataCollectionService : DataCollection.DataCollectionBase
{
    public const string ClientIdHeader = "x-client-id";

    private readonly PlanRegistry _registry;
    private readonly ServerOptions _options;

    public DataCollectionService(PlanRegistry registry, ServerOptions options)
    {
        _registry = registry;
        _options = options;
    }

    public override Task<PlanInfo> CreatePlan(CreatePlanRequest request, ServerCallContext context)
    {
        var sensors = request.Sensors.Select(s => (SensorId)(int)s).ToArray();
        var plan = Translate(() => _registry.Create(
            ClientId(context), sensors, ClampToInt(request.SampleRateHz), ClampToInt(request.BufferSize)));
        return Task.FromResult(ToInfo(plan));
    }

    public override Task<PlanInfo> ActivatePlan(PlanRef request, ServerCallContext context) =>
        Task.FromResult(ToInfo(Translate(() => _registry.Activate(ClientId(context), request.PlanId))));

    public override Task<PlanInfo> DeactivatePlan(PlanRef request, ServerCallContext context) =>
        Task.FromResult(ToInfo(Translate(() => _registry.Deactivate(ClientId(context), request.PlanId))));

    public override Task<PlanInfo> GetPlan(PlanRef request, ServerCallContext context) =>
        Task.FromResult(ToInfo(Translate(() => _registry.Get(ClientId(context), request.PlanId))));

    public override Task<DeletePlanResponse> DeletePlan(PlanRef request, ServerCallContext context)
    {
        var stats = Translate(() => _registry.Delete(ClientId(context), request.PlanId));
        return Task.FromResult(new DeletePlanResponse { FinalCounters = ToCounters(stats) });
    }

    public override async Task StreamTraces(
        StreamTracesRequest request, IServerStreamWriter<TraceBatch> responseStream, ServerCallContext context)
    {
        var plan = Translate(() => _registry.Get(ClientId(context), request.PlanId));
        var reader = Translate(plan.AttachStream);
        var ct = context.CancellationToken;
        var items = new List<PlanSample>(_options.MaxBatchSamples);

        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                items.Clear();
                while (items.Count < _options.MaxBatchSamples && reader.TryRead(out var item)) items.Add(item);
                if (items.Count == 0) continue;

                var batch = BuildBatch(plan, items, isFinal: false);
                try
                {
                    await responseStream.WriteAsync(batch, ct).ConfigureAwait(false);
                }
                catch
                {
                    // They left the buffer but never reached the client: count them, don't lose them silently.
                    plan.AddSendFailed(items.Count);
                    throw;
                }
                plan.AddDelivered(items.Count);
            }

            // The writer was completed (plan deactivated or deleted) and the buffer is fully drained.
            items.Clear();
            await responseStream.WriteAsync(BuildBatch(plan, items, isFinal: true), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or cancelled. The plan stays active and keeps buffering (bounded).
        }
        finally
        {
            plan.DetachStream();
        }
    }

    private static TraceBatch BuildBatch(TracePlan plan, List<PlanSample> items, bool isFinal)
    {
        var batch = new TraceBatch { PlanId = plan.Id, Final = isFinal, Counters = ToCounters(plan.Stats) };
        var sensors = plan.Spec.Sensors;
        foreach (var item in items)
        {
            var sample = new TraceSample
            {
                Sequence = (ulong)item.PlanSequence,
                TimestampNs = item.Sample.TimestampNs,
            };
            for (int i = 0; i < sensors.Count; i++)
            {
                sample.Values.Add(new SensorValue
                {
                    Sensor = (Sensor)(int)sensors[i],
                    Value = item.Sample.Get(sensors[i]),
                });
            }
            batch.Samples.Add(sample);
        }
        return batch;
    }

    private static PlanInfo ToInfo(TracePlan plan)
    {
        var info = new PlanInfo
        {
            PlanId = plan.Id,
            SampleRateHz = (uint)plan.Spec.SampleRateHz,
            BufferSize = (uint)plan.Spec.BufferSize,
            State = plan.State == Core.PlanState.Active ? Contracts.PlanState.Active : Contracts.PlanState.Inactive,
            Counters = ToCounters(plan.Stats),
        };
        foreach (var s in plan.Spec.Sensors) info.Sensors.Add((Sensor)(int)s);
        return info;
    }

    private static PlanCounters ToCounters(PlanStats s) => new()
    {
        Produced = (ulong)s.Produced,
        Delivered = (ulong)s.Delivered,
        DroppedOverflow = (ulong)s.DroppedOverflow,
        DroppedUpstream = (ulong)s.DroppedUpstream,
        DroppedDiscarded = (ulong)s.DroppedDiscarded,
        Pending = (ulong)s.Pending,
    };

    private static string ClientId(ServerCallContext context)
    {
        var entry = context.RequestHeaders.FirstOrDefault(h => h.Key == ClientIdHeader);
        return string.IsNullOrWhiteSpace(entry?.Value) ? context.Peer : entry.Value;
    }

    private static int ClampToInt(uint value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private static T Translate<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (PlanException e)
        {
            var code = e.Error switch
            {
                PlanError.Invalid => StatusCode.InvalidArgument,
                PlanError.NotFound => StatusCode.NotFound,
                PlanError.NotActive => StatusCode.FailedPrecondition,
                PlanError.AlreadyStreaming => StatusCode.Aborted,
                PlanError.LimitExceeded => StatusCode.ResourceExhausted,
                _ => StatusCode.Unknown,
            };
            throw new RpcException(new Status(code, e.Message));
        }
    }
}
