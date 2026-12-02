# Results

Does high-frequency data collection disturb the control loop, and how much does separating the data path from
the control path help? Everything below was measured with the code in this repository. Raw data is in
[`results/mac-benchmark.json`](results/mac-benchmark.json) and the full generated tables are in
[`results/mac-tables.md`](results/mac-tables.md).

Modeled on SEMI EDA concepts. This is not an implementation of, and makes no compliance claim about, any SEMI standard.
All sensor data is simulated.

## Short answer

- **Collecting data did not disturb the control loop in a way I could measure.** With 0 to 20 clients and 10 Hz to
  1 kHz per plan, the control loop's timing stayed within the same spread as with no clients, apart from one 46 ms
  outlier in a single run.
- **I could not show that the decoupled design (B) has less jitter than the coupled design (A).** The run-to-run spread
  is larger than the difference between designs in almost every row. In one row (5 clients at 100 Hz) B was clearly
  worse in all three runs, and I don't know why.
- **The clear result is CPU.** At 20 clients the decoupled design used about 43% less server CPU at 100 Hz
  (0.69 vs 1.21 cores) and about 35% less at 1000 Hz (0.80 vs 1.24 cores). The ranges across runs don't overlap.
- **No samples were dropped in any of the 60 runs**, and no client saw an out-of-order sample. The benchmark
  clients read as fast as they can, so the buffers never filled. Dropping under a slow client is covered by the
  tests, not by these numbers.

## What was compared

Both designs sit behind the same interface. Once per 10 ms iteration the control loop hands over the sensor samples
that became due (the simulated sensors produce 1,000 samples/s). A plan at 10, 100 or 1000 Hz picks every 100th,
10th or every sample.

- **A, coupled.** The loop copies each block into a shared buffer under a lock. Each active plan has its own
  reader thread that takes the same lock briefly to copy out what it hasn't seen. I wrote the well-behaved version
  (short critical section, no work while holding the lock), so this is not a test of a careless design.
- **B, decoupled.** The loop writes into a lock-free ring and returns. It takes no lock and never waits. One
  dispatcher thread reads the ring and feeds every plan.

Everything after the plan buffers (gRPC, protobuf, client connections) is the same in both.

**Each run:** a fresh server starts in the benchmark process, then 1.5 s of warm-up, then a 15 s measurement window
with N clients (one plan each, 4 sensors, 1,000-sample buffer, own HTTP/2 connection, reading as fast as possible).
The clients run in a separate process on the same machine. Jitter is |time between iteration starts - 10 ms|.
Settings were run interleaved, 3 repetitions each, alternating which design went first.

## Main result: Apple M1 Pro

Apple M1 Pro, 8 logical cores, macOS (Darwin 25.6.0, arm64), .NET 8.0.34. The tool prints the CPU as "unknown" on
macOS, so I read the name with `sysctl`. Run on a laptop with `caffeinate`; I did not control the power mode.
Values are the mean of 3 runs. Deviation is in microseconds.

| Clients | Rate | p99 A | p99 B | max A | max B | CPU A (cores) | CPU B (cores) |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 0 | - | 2633 | 2237 | 5456 | 5933 | 0.16 | 0.16 |
| 1 | 10 Hz | 1839 | 2510 | 4668 | 8681 | 0.20 | 0.20 |
| 1 | 100 Hz | 2177 | 1921 | 6305 | 4217 | 0.39 | 0.42 |
| 1 | 1000 Hz | 2369 | 2396 | 8224 | 6076 | 0.42 | 0.43 |
| 5 | 10 Hz | 2795 | 3518 | 7885 | 8644 | 0.22 | 0.20 |
| 5 | 100 Hz | 747 | 2885 | 3453 | 13233 | 0.64 | 0.50 |
| 5 | 1000 Hz | 1531 | 1605 | 5543 | 6238 | 0.58 | 0.52 |
| 20 | 10 Hz | 1895 | 2676 | 5722 | 6320 | 0.28 | 0.21 |
| 20 | 100 Hz | 512 | 1039 | 3886 | 4419 | 1.21 | 0.69 |
| 20 | 1000 Hz | 453 | 474 | 2795 | 15674 | 1.24 | 0.80 |

What the table shows:

- **The median is tiny and the tail is large.** p50 deviation was about 0.4 to 0.6 us in every row, but p99 was
  about 2 to 3 ms with no clients at all. That is the operating system's timer behaviour, not data collection.
- **More load did not make the tail worse.** With 20 clients at 100 and 1000 Hz, p99 was often far lower than with
  none, sometimes tens of microseconds (A: 58.6, 43.6, 14.4, 9.8; B: 12.2, 1.4). Individual runs swing between about 1 us and 5,000 us. I
  suspect busy cores stay awake and sleeps wake more precisely, but I did not test that.
- **A vs B jitter is not settled.** The p99 ranges overlap in 9 of 10 rows. The exception is 5 clients at 100 Hz,
  where B was worse in all three runs (p99 2060 to 4348 us vs 98 to 1230 us for A). One B run at 20 clients and
  1000 Hz had a 46 ms worst case, which is why the mean max for that row is so high. It happened once.
- **CPU is consistent.** B used less server CPU from 5 clients at 100 Hz upward, and the ranges don't overlap at
  5 x 100 Hz, 20 x 10 Hz, 20 x 100 Hz and 20 x 1000 Hz. With one client the two are equal.
- **GC pauses were similar** for both designs (about 31 vs 32 ms per window at 20 x 1000 Hz).

## Second data point: Linux VM

An earlier full run on a 4-vCPU Xeon VM (Ubuntu 24.04, 72 runs, including 50 and 100 clients) is in
[`results/benchmark.json`](results/benchmark.json) and [`results/stress.json`](results/stress.json). It points the same
way: no measurable jitter difference at up to 20 clients, no dropped samples, and a clear CPU difference
(20 clients at 1 kHz: 0.55 cores for A vs 0.26 for B; 100 clients: 1.26 vs 0.42). Its tail was much smaller than the
Mac's (p99 about 160 to 240 us with no clients), and at 50 and 100 clients both designs had worst cases of tens of
milliseconds along with GC pauses. I did not find the cause.

Timer check on the same VM ([`results/timer.txt`](results/timer.txt)): `Thread.Sleep(1)` takes about 1.1 ms, so
a loop that only sleeps can't hit a 10 ms deadline closely. Running the loop alone for 20 s:

| Scheduling | p50 deviation | p99 | max |
|---|---:|---:|---:|
| Sleep only | 165.2 us | 1040.2 us | 3782.4 us |
| Sleep, then spin the last 2 ms (default) | 0.3 us | 5.6 us | 1609.1 us |

I did not run the timer check on the Mac.

## Why it looks like this

What the data shows: A runs one polling thread per plan, each taking the shared lock about 1,000 times a second at
1 kHz, so more plans means more CPU. B has one dispatcher thread however many plans exist. That matches the CPU gap.

What I think but did not prove:

- A's lock didn't hurt jitter because the critical section is a few microseconds long and the machine had spare cores.
  I'd expect trouble if a reader were descheduled while holding the lock, but I didn't push the machine that hard.
- B's costs: data reaches clients by polling (up to about 1 ms of delay), the ring has a fixed size (8,192
  samples) beyond which new samples are dropped and counted, and one dispatcher serves every plan.
- Unexplained: why B was clearly worse at 5 clients x 100 Hz, and why the client load generator itself used
  less CPU with B at 20 x 100 Hz (0.54 vs 1.06 cores).

## Limits

- One laptop and one VM, no real-time scheduling, no isolated cores. Clients share the server's cores over loopback,
  so this is not a network test.
- 3 runs per setting, reported as mean and range, with no significance tests. A 15 s window is 1,500 iterations, so
  p99.9 and max are nearly the same number and are the noisiest columns.
- The benchmark never overflowed a buffer. The drop-oldest policy and the accounting are checked in the tests.
- Windows was not tested. Its timer behaves differently from Linux and macOS.
- The coupled design is the careful version, so the gap to B is on the small side compared with a careless lock.
- The Linux run stopped once at run 46 because my load generator crashed on shutdown. I fixed the client and resumed;
  the note is recorded in `results/benchmark.json`. The Mac run completed in one go.

## Reproduce

```bash
dotnet build -c Release && dotnet test -c Release
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --out results/mac-benchmark.json
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll report --in results/mac-benchmark.json --out results/mac-tables.md
```

The benchmark takes about 20 minutes. Run it on an otherwise idle machine. If it is interrupted, add `--resume`.
