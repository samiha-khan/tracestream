# equipment-data-collection

[![CI](https://github.com/samiha-khan/equipment-data-collection/actions/workflows/ci.yml/badge.svg)](https://github.com/samiha-khan/equipment-data-collection/actions/workflows/ci.yml)

A C# / .NET 8 experiment in keeping **high-frequency equipment data collection out of the control loop**,
modeled on SEMI EDA ("Interface A") concepts: clients define data collection plans at runtime and receive trace
data as gRPC server streams, while the equipment's control loop runs separately.

> **Not a standards implementation.** This project is *modeled on SEMI EDA concepts*. It does not implement,
> and makes no claim of compliance with, any SEMI standard.

The question it answers, with measured numbers: **does high-frequency data collection disturb the control loop,
and how much does separating the control path from the data path help?** The short, honest answer on the machine
I used is in [Results](#results); the full tables and caveats are in [results.md](results.md).

## What is in it

- **Chamber simulator** - a process chamber with temperature, pressure, RF power and gas-flow sensors that evolve
  over time with noise, sampled at 1 kHz.
- **Control loop** - a fixed-period (default 10 ms) PID loop on temperature. It uses an absolute schedule, a
  `Stopwatch`-based hybrid sleep-then-spin wait, and records every iteration's actual start time so jitter can be
  measured. (Why it spins: on this machine `Thread.Sleep(1)` takes about 1.09 ms, so sleeping alone cannot hit a
  deadline more precisely than about a millisecond. See [results.md](results.md#timer-resolution-why-the-loop-spins-at-the-end).)
- **gRPC service** ([protobuf](src/Edc.Contracts/Protos/edc.proto)) - `CreatePlan`, `ActivatePlan`, `DeactivatePlan`,
  `DeletePlan`, `GetPlan`, and the server-streaming `StreamTraces`. A plan chooses sensors, a sample rate and a buffer
  size. Many clients can connect at once; each sees only its own plans (identified by an `x-client-id` header).
- **Slow-client policy** - each plan has a bounded buffer. When it is full the **oldest** sample is dropped and
  counted. Nothing is lost silently: every message carries per-plan counters
  (`produced = delivered + dropped + pending`), and sequence numbers show gaps.
- **Two designs, selected by config** (`--design coupled|decoupled`):
  - **A, coupled** - the control loop writes sensor samples into a shared buffer under a lock; one reader thread
    per plan takes the same lock to read them.
  - **B, decoupled** - the control loop writes into a lock-free single-producer/single-consumer ring and never
    waits; one dispatcher thread feeds all plans.
- **Benchmark harness** - measures control-loop jitter (p50 / p99 / max deviation from the period) for both designs
  while varying the number of clients and the per-plan sample rate, plus delivered and dropped samples, CPU and GC.
- **Tests** - 48 xUnit tests, including real gRPC streaming over loopback.

## Demo

Excerpt of a real run (the server starts, a client creates and activates a plan, then streams it; the chamber is
heating toward its 350 degC setpoint):

```text
Edc.Server listening on http://127.0.0.1:5080
Design: Decoupled, control period: 10 ms, sensor rate: 1000 Hz

$ Edc.Bench watch --rate 10 --sensors temperature,pressure
CreatePlan     -> plan-1  sensors=[Temperature, Pressure]  rate=10 Hz  buffer=1000
ActivatePlan   -> active
StreamTraces   -> streaming for 5 s

seq=    0  06:23:31.550  Temperature   173.093  Pressure       20.633
seq=    1  06:23:31.650  Temperature   178.755  Pressure       20.557
seq=    2  06:23:31.750  Temperature   184.517  Pressure       20.655
seq=    3  06:23:31.850  Temperature   189.661  Pressure       20.738
seq=    4  06:23:31.950  Temperature   194.923  Pressure       20.716
seq=    5  06:23:32.050  Temperature   200.224  Pressure       20.638
  ...
  -- counters: produced=11 delivered=10 dropped=0 pending=0
  ...
seq=   49  06:23:36.450  Temperature   344.698  Pressure       21.080

Received 50 samples. Final counters: produced=51 delivered=51 dropped=0 pending=0
DeletePlan     -> done
```

(The client printed 50 samples while the server counted 51 as delivered: the client's 5 s timer stopped the stream
with the last sample still in flight.)

The full terminal recording is in [`docs/demo.cast`](docs/demo.cast) (asciinema format). Play it with
`asciinema play docs/demo.cast`, or re-create it with `scripts/demo.sh`.

## Results

Measured on a 4-vCPU Intel Xeon @ 2.10 GHz VM running Ubuntu 24.04 and .NET 8.0.34, 3 repetitions per
configuration, 15 s windows, 10 ms control period. Full tables, method and limitations: [results.md](results.md).

- **In the requested matrix (0 to 20 clients, 10 Hz to 1 kHz per plan, up to about 20,000 samples/s) I could not
  measure a difference in control-loop jitter between A and B.** Median deviation was 0.2 to 0.4 us for both. The
  tail percentiles vary from run to run by more than they differ between designs, and the ranges overlap.
- **The machine's own noise is larger than any design effect I saw.** With zero clients (no data collection at all)
  the mean p99 deviation was 163 us (A runs) and 243 us (B runs), and the mean worst iteration was 3.6 to 4.3 ms off.
- **The clear difference is CPU, not jitter.** At 20 clients x 1 kHz the server used 0.55 cores (A) vs 0.26 (B);
  at 100 clients x 1 kHz, 1.26 vs 0.42. Design A spends a polling thread per plan.
- **At 50 to 100 clients both designs showed worst-case deviations of tens of milliseconds in some runs**, alongside
  garbage-collection pauses. My guess is that the runtime, not the lock, dominates there, and that decoupling the
  loop from locks does not decouple it from the GC. I did not prove that.
- **Nothing was dropped in any benchmark run** (the clients always kept up). The overflow policy is exercised by the
  tests, not by the benchmark.
- Linux-only measurements on a shared VM; the coupled design here is the careful version (short critical sections),
  not a naive one. Read [results.md](results.md) before drawing conclusions.

## Build, run, test

Requires the .NET 8 SDK.

```bash
dotnet build -c Release
dotnet test -c Release
```

Run the server (Design B by default) and a client:

```bash
dotnet src/Edc.Server/bin/Release/net8.0/Edc.Server.dll --port 5080 --design decoupled
```

```bash
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll watch --address http://127.0.0.1:5080 --rate 10 --sensors temperature,pressure
```

Reproduce the measurements (commands and timings are in [results.md](results.md#reproduce)):

```bash
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --out results/benchmark.json
```

## Layout

| Path | What |
|---|---|
| `src/Edc.Core` | Chamber model, PID, control loop, plan model, the two data paths, the lock-free ring |
| `src/Edc.Contracts` | Protobuf definition and generated gRPC code |
| `src/Edc.Server` | ASP.NET Core gRPC host |
| `src/Edc.Bench` | Benchmark harness, load generator, report generator, `watch` client, timer calibration |
| `tests/Edc.Tests` | xUnit tests |
| `results/` | Raw benchmark data (JSON) and generated tables |

## Tests

The suite covers: plan lifecycle and rejection of invalid plans (unknown sensor, zero rate, rate above the sensor
rate, bad buffer); streamed samples arriving in order with the right sensor ids, values and timestamps; ownership
between clients; delivered + dropped = produced under load for both designs (with fast and deliberately stalled
clients, including loss at the tail of a full ring); and that, with Design B, the control loop does not wait for
stalled clients. CI builds and runs it on every push.
