# tracestream

[![CI](https://github.com/samiha-khan/tracestream/actions/workflows/ci.yml/badge.svg)](https://github.com/samiha-khan/tracestream/actions/workflows/ci.yml)

Does collecting high-frequency equipment data disturb the control loop, and does keeping the two apart help?
This C# / .NET 8 project measures it.

> Modeled on SEMI EDA concepts. It does not implement, and does not claim compliance with, any SEMI standard.

## What it is

A simulated process chamber with a 10 ms control loop, and a gRPC service that streams its sensor data to clients.
A client creates a plan (which sensors, how fast, how much buffer) and receives the data as a stream. If a client is
too slow, the oldest samples are dropped and counted, never lost silently.

There are two designs, chosen with `--design`: **coupled** (loop and collectors share data under a lock) and
**decoupled** (the loop writes to a lock-free ring and never waits).

All sensor data is simulated. The timings are real measurements.

**Result (Apple M1 Pro, 3 runs per setting):** collecting data did not measurably disturb the control loop, and the
two designs did not differ clearly in jitter. The decoupled design used about 35 to 43% less server CPU with 20
clients. Details and caveats are in [results.md](results.md).

## Run it

Needs the .NET 8 SDK.

```bash
dotnet test -c Release

# terminal 1: server
dotnet run -c Release --project src/Edc.Server -- --port 5080 --design decoupled

# terminal 2: client
dotnet run -c Release --project src/Edc.Bench -- watch --address http://127.0.0.1:5080
```

`docs/demo.cast` is a recording of this (`asciinema play docs/demo.cast`).

## Code

`src/Edc.Core` has the simulator, control loop and both designs. `src/Edc.Server` is the gRPC service,
`src/Edc.Contracts` the protobuf, `src/Edc.Bench` the benchmark and client, `tests/Edc.Tests` the tests.
