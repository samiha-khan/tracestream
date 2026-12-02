# Results

Does high-frequency data collection disturb the control loop, and how much does separating the data path from
the control path help? Everything below was measured with the code in this repository. Raw data and the full
generated tables are in [`results/`](results/).

Modeled on SEMI EDA concepts. This is not an implementation of, and makes no compliance claim about, any SEMI standard.
All sensor data is simulated.

## Short answer

- **Collecting data did not disturb the control loop, and the timing did not get worse as load went up.** With 0 to
  20 clients and 10 Hz to 1 kHz per plan, the loop's timing stayed within the same spread as with no clients.
- **Separating the data path saves CPU, consistently.** The decoupled design (B) used about 40% less server CPU
  than the coupled design (A) at 20 clients, on every data set (Mac, and a Linux VM), with non-overlapping ranges.
- **It did not improve jitter, and at 20 clients it was slightly worse at p99.** On the Mac, median p99 was 1175 us
  for B vs 669 us for A at 100 Hz, and 1492 vs 812 us at 1 kHz. On the Linux VM it was 475 vs 64 us. With half the
  clients stalled the gap was larger (B 1.8 ms, A under 20 us). All of this is well under the 10 ms period, and B's
  worst case (max) was not worse than A's. I have a guess for why, but I did not prove it (see below).
- **A careless lock did not hurt.** Holding the lock while handing samples to the plan (A2) behaved like A.
- **A stalled client does not disturb the loop in any design.** With 10 of 20 clients never reading, the worst-case
  deviation stayed under 9 ms in every run, about 8,670 samples/s were dropped, and every dropped sample was counted.
- **No samples were dropped in any of the 96 Mac runs where the clients read at full speed.**

## What was compared

Both designs sit behind the same interface. Once per 10 ms iteration the control loop hands over the sensor samples
that became due (the simulated sensors produce 1,000 samples/s). A plan at 10, 100 or 1000 Hz picks every 100th,
10th or every sample.

- **A, coupled.** The loop copies each block into a shared buffer under a lock. Each active plan has its own
  reader thread that takes the same lock briefly to copy out what it hasn't seen.
- **A2, coupled, careless.** Same as A, but the reader hands samples to its plan (decimation, buffer write, waking
  the gRPC stream) while still holding the lock.
- **B, decoupled.** The loop writes into a lock-free ring and returns. It takes no lock and never waits. One
  dispatcher thread reads the ring and feeds every plan.

Everything after the plan buffers (gRPC, protobuf, client connections) is the same in all three.

**Each run:** a fresh server starts in the benchmark process, then 1.5 s of warm-up, then a 15 s measurement window
with N clients (one plan each, 4 sensors, 1,000-sample buffer, own HTTP/2 connection). The clients run in a separate
process on the same machine. Jitter is |time between iteration starts - 10 ms|. Settings were run interleaved,
alternating which design went first. Deviation is in microseconds.

## Apple M1 Pro: 0 to 20 clients, designs A and B

Apple M1 Pro, 8 logical cores, macOS (Darwin 25.6.0, arm64), .NET 8.0.34. The tool prints the CPU as "unknown" on
macOS, so I read the name with `sysctl`. A laptop run with `caffeinate`; I did not control the power mode.
60 runs, 3 per setting. Values are means. Full tables: [`results/mac-tables.md`](results/mac-tables.md).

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

- p50 deviation was about 0.4 to 0.6 us in every row. The tail is large: with no clients at all p99 is about
  2 to 3 ms, so that is the operating system's timer behaviour, not data collection.
- With 20 clients at 100 and 1000 Hz, p99 was often far lower than with none (tens of microseconds in some runs).
- One B run at 20 clients and 1000 Hz had a 46 ms worst case, which is why that row's mean max is high. It happened once.

## Apple M1 Pro: three designs at 20 clients

36 runs, 6 per cell. Medians (range), so one outlier cannot move a cell. Full tables:
[`results/mac-three-tables.md`](results/mac-three-tables.md).

| Rate | Design | p99 | max | Server CPU (cores) |
|---:|---|---:|---:|---:|
| 100 Hz | A | 669 (7-950) | 6289 (1784-9338) | 1.06 |
| 100 Hz | A2 | 706 (447-1644) | 5236 (3164-10779) | 1.06 |
| 100 Hz | B | 1175 (901-2614) | 5726 (2595-10076) | 0.62 |
| 1000 Hz | A | 812 (9-1379) | 8848 (1630-24927) | 1.14 |
| 1000 Hz | A2 | 199 (74-676) | 3689 (1296-20374) | 1.17 |
| 1000 Hz | B | 1492 (1113-2554) | 5348 (3170-10964) | 0.70 |

B uses about 42% less CPU at 100 Hz and about 39% less at 1000 Hz. B's p99 is higher than A's at both rates, with
only a small overlap in the ranges. The max column shows no consistent difference. A2 is not worse than A.

## Apple M1 Pro: stalled clients

20 clients at 1000 Hz, 10 of them attach a stream and never read it. 9 runs, 3 per design, medians (range).
Full tables: [`results/mac-stalled-tables.md`](results/mac-stalled-tables.md).

| Design | p99 | max | Server CPU (cores) |
|---|---:|---:|---:|
| A | 6.4 (6.1-18.5) | 245 (28-7128) | 0.97 |
| A2 | 8.8 (6.5-11.8) | 32 (20-2997) | 0.93 |
| B | 1774 (1270-1935) | 6165 (4652-8714) | 0.56 |

In all three designs, about 10,659 samples/s were delivered and about 8,666/s dropped. The ten stalled plans keep
1,000 samples each in their buffers, about 667/s over the window, so delivered + dropped + buffered is about 19,990
of the 20,000 samples/s produced. The control loop's worst case stayed under 9 ms in every run. So a stalled client
costs that client its own samples, not the loop its timing.

## Linux VM, second data point

A 4-vCPU Xeon VM (Ubuntu 24.04), same code. Earlier runs ([`results/benchmark.json`](results/benchmark.json), 72 runs
including 50 and 100 clients) showed the same CPU gap: 20 clients at 1 kHz used 0.55 cores for A vs 0.26 for B, and
100 clients 1.26 vs 0.42. A later 11-run sample at 20 clients and 1 kHz gave median p99 of 64 us for A, 84 us for A2
and 475 us for B, with CPU 0.58 to 0.68, 0.57 to 0.63 and 0.26 to 0.31 cores. Two A2 runs in an early 3-run batch had
118 ms and 150 ms worst cases, but `Publish` took under 100 us in both, so the loop was not waiting on the lock. They
did not reappear in 8 further runs, and I could not explain them. Stalled clients on this VM also left the loop's
worst case under 8 ms in all three designs.

Timer check ([`results/timer.txt`](results/timer.txt)): `Thread.Sleep(1)` takes about 1.1 ms, so a loop that only
sleeps can't hit a 10 ms deadline closely. Running the loop alone for 20 s:

| Scheduling | p50 deviation | p99 | max |
|---|---:|---:|---:|
| Sleep only | 165.2 us | 1040.2 us | 3782.4 us |
| Sleep, then spin the last 2 ms (default) | 0.3 us | 5.6 us | 1609.1 us |

I did not run the timer check on the Mac.

## Why it looks like this

What the data shows: A runs one polling thread per plan, so more plans means more CPU. B has one dispatcher thread
however many plans exist. That matches the CPU gap.

What I think but did not prove:

- **Why B's p99 is higher.** With no clients p99 is already about 2.5 ms, and it falls as the CPU gets busier. A and A2
  keep about one core busy; B keeps about 0.6 to 0.7. My guess is that when cores sit idle, waking the sleeping control
  thread takes longer, so doing less work gives worse timing. A test would be to add a busy background thread to B and
  see whether its p99 falls to match A. I haven't run it.
- **Why a careless lock did not hurt.** The critical section is still short, and the machine had spare cores. Trouble
  would need a reader descheduled while holding the lock, which I never saw.
- **B's own costs.** Data reaches clients by polling (up to about 1 ms of delay), the ring has a fixed size (8,192
  samples) beyond which new samples are dropped and counted, and one dispatcher serves every plan.

Unexplained: why B was clearly worse at 5 clients and 100 Hz in the first Mac run, and why A2's p99 was lowest at
1000 Hz.

## Limits

- One laptop and one VM, no real-time scheduling, no isolated cores. Clients share the server's cores over loopback,
  so this is not a network test.
- 3 to 11 runs per setting, with no significance tests. A 15 s window is 1,500 iterations, so p99.9 and max are nearly
  the same number and are the noisiest columns.
- A2 is one careless variant. Other careless designs, for example serializing under the lock, were not tested.
- Only one kind of stalled client was tested (never reads). Slow-but-reading clients were not.
- Windows was not tested. Its timer behaves differently from Linux and macOS.
- The first Linux run stopped once at run 46 because my load generator crashed on shutdown. I fixed the client and
  resumed; the note is recorded in `results/benchmark.json`. The Mac runs completed in one go.

## Reproduce

```bash
dotnet build -c Release && dotnet test -c Release
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --out results/mac-benchmark.json
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 6 --clients 20 --rates 100,1000 --designs coupled,coupledNaive,decoupled --out results/mac-three-designs.json
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --clients 20 --rates 1000 --stalled 10 --designs coupled,coupledNaive,decoupled --out results/mac-stalled.json
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll report --in results/mac-three-designs.json --out results/mac-three-tables.md
```

The three runs take about 30 minutes together. Run them on an otherwise idle machine. If one is interrupted, add `--resume`.
