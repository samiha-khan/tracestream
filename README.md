# tracestream

[![CI](https://github.com/samiha-khan/tracestream/actions/workflows/ci.yml/badge.svg)](https://github.com/samiha-khan/tracestream/actions/workflows/ci.yml)

Does high-frequency data collection disturb an equipment control loop, and how much does separating the control
path from the data path help? A C# / .NET 8 experiment with gRPC streaming of simulated chamber data, measured.

> **Not a standards implementation.** Modeled on SEMI EDA concepts. It does not implement, and makes no claim of
> compliance with, any SEMI standard.

## What it does

- **Chamber simulator and control loop:** four sensors (temperature, pressure, RF power, gas flow) sampled at 1 kHz,
  and a 10 ms PID loop that records every iteration's start time so jitter can be measured.
- **gRPC data collection:** clients create, activate, deactivate and delete collection plans at runtime and receive
  `StreamTraces`. Each plan has a bounded buffer; when a client is slow the oldest sample is dropped and counted, never
  lost silently.
- **Two designs, one flag:** `--design coupled` shares sensor state under a lock; `--design decoupled` hands samples
  to a lock-free ring and never waits on collection.
- **Benchmark and tests:** a benchmark harness, 48 xUnit tests, and CI on every push.

## About the data

**All sensor data is simulated.** The chamber is a simple first-order model with Gaussian noise, not recorded
equipment data. The timing and throughput measurements are real (they come from running this code on a real
machine), but they say nothing about real tool behavior.

## Result

On the 4-vCPU VM I used, **I could not measure a difference in control-loop jitter between the two designs** at up
to 20 clients and 20,000 samples/s. The VM's own noise was larger than any design effect. The clear difference was
CPU: at 20 clients x 1 kHz the coupled design used 0.55 cores and the decoupled one 0.26. No samples were dropped
in any benchmark run. Tables, method, and limitations are in **[results.md](results.md)**.

## Run it

Needs the .NET 8 SDK.

```bash
dotnet build -c Release
dotnet test -c Release
```

```bash
# terminal 1: the server
dotnet run -c Release --project src/Edc.Server -- --port 5080 --design decoupled
```

```bash
# terminal 2: a client that prints live samples
dotnet run -c Release --project src/Edc.Bench -- watch --address http://127.0.0.1:5080 --rate 10
```

A recording of this is in [`docs/demo.cast`](docs/demo.cast) (`asciinema play docs/demo.cast`). To reproduce the
benchmark, see [results.md](results.md#reproduce).

## Code

`src/Edc.Core` (simulator, control loop, the two designs) · `src/Edc.Server` (gRPC host) ·
`src/Edc.Contracts` (protobuf) · `src/Edc.Bench` (benchmark and client) · `tests/Edc.Tests`
