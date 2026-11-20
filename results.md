# Results

Does high-frequency data collection disturb an equipment control loop, and how much does separating the
control path from the data path help? This is what I measured on one machine. Every number below was produced
by the code in this repository; the raw per-run data is in [`results/benchmark.json`](results/benchmark.json) and
[`results/stress.json`](results/stress.json), and the tables are generated from it by `Edc.Bench report`.

This project is modeled on SEMI EDA concepts. It does not implement, and does not claim compliance with, any SEMI standard.

## Short answer

- **In the matrix I was asked to run (0 to 20 clients, 10 Hz to 1 kHz per plan, up to about 20,000 samples/s in
  total), I could not measure a difference in control-loop jitter between the coupled design (A) and the
  decoupled design (B).** The median deviation from the 10 ms period was 0.2 to 0.4 us for both designs in every
  configuration. The tail percentiles (p99, max) differ from run to run by more than they differ between designs,
  and the A and B ranges overlap almost everywhere. B was not consistently better; in several rows it was worse.
- **The noise floor on this machine is larger than any design effect I could see.** With zero clients (no data
  collection at all) the p99 deviation was 163 us (A runs) and 243 us (B runs), and the worst iteration was
  off by 3.6 ms (A runs, mean) and 4.3 ms (B runs, mean). That is scheduler and hypervisor noise on a shared 4-vCPU VM, not code under test; the two
  designs are identical when no plans exist, so the 163 vs 243 gap is also a measure of how noisy a 3-run mean is.
- **The one difference that was clear and repeatable is CPU cost, not jitter.** The coupled design runs a polling
  reader thread per active plan; the decoupled design runs one dispatcher thread. At 20 clients x 1 kHz the server
  process used 0.55 cores (A) vs 0.26 cores (B), with non-overlapping ranges across repetitions. At 50 and 100
  clients (an extension beyond the requested matrix) it was 0.89 vs 0.33 and 1.26 vs 0.42 cores.
- **Under heavier load (50 and 100 clients, 1 kHz each) both designs showed worst-case deviations of tens of
  milliseconds in some runs, several control periods.** Garbage-collection pauses also appeared at that load.
  The decoupled design had a lower p99 on average (mean 37.7 vs 48.9 us at 50 clients, 79.5 vs 111 us at 100) but
  the ranges overlap, and the worst cases were similar for both. See the discussion below; I did not isolate
  the cause.
- **No sample was dropped in any of the 72 benchmark runs.** The benchmark clients read as fast as they can, so
  the per-plan buffers never filled. The drop-oldest policy and its accounting are verified by the unit and
  integration tests (where clients are deliberately stalled), not by the benchmark. Delivered samples per second
  matched the produced rate in every configuration (within 0.1%, the slack being window boundaries), and no client ever saw an out-of-order sequence number.

So: on this machine, at these loads, separating the data path did not measurably improve control-loop jitter. It
reduced the CPU the data path consumed. I would not claim more than that from this data.

## What was compared

Both designs sit behind the same seam: the control loop calls `ISampleSink.Publish` once per iteration with the
samples that became due since the last iteration (the simulated sensors produce 1,000 samples/s, so about 10 per
10 ms iteration). A plan at 10, 100 or 1,000 Hz selects every 100th, 10th or every sample from that stream.

**Design A, coupled (`CoupledDataPath`).** `Publish` takes a lock and copies the block into a shared history buffer.
Each active plan has its own reader thread that wakes every 1 to 10 ms (about once per sample period), takes the
same lock to copy out the samples it has not seen, releases it, and then decimates and enqueues them into the plan's
bounded buffer. The critical sections are deliberately short (a copy loop, no allocation, no I/O). I wrote the
well-behaved version of the coupled design on purpose, so this is **not** a measurement of a naive design that
decimates or serializes while holding the lock; such a design would likely look worse and I did not test it.

**Design B, decoupled (`DecoupledDataPath`).** `Publish` copies the block into a lock-free single-producer /
single-consumer ring and returns. It takes no lock, makes no system call, and never waits for or signals a
consumer. One dispatcher thread polls the ring every 1 ms and offers samples to every active plan. If the ring
is full the new samples are not written and are counted as dropped (detected through sequence-number gaps, including
loss at the tail), never silently lost.

Everything downstream of the plan buffers (the gRPC streaming code, protobuf serialization, client connections) is
identical in both designs. So any difference comes only from the data path in the middle.

**Per run:** a fresh server (control loop plus gRPC service) is started in the benchmark process; 1.5 s of warm-up
lets the JIT settle; a separate load-generator process starts N clients, each with its own HTTP/2 connection and its
own plan (4 sensors, 1,000-sample buffer); once every client is receiving data, a 15 s measurement window begins.
Jitter is computed only over the iterations inside that window: the deviation is |interval between consecutive
iteration starts - 10 ms|. The 20 configurations were run in an interleaved order, 3 repetitions each, alternating
which design went first.

## Timer resolution (why the loop spins at the end)

On this machine ([`results/timer.txt`](results/timer.txt)), `Thread.Sleep(1)` over 1,000 calls took 1.035 ms at the
minimum, 1.093 ms at p50, 1.183 ms at p99 and 1.568 ms at the maximum; `Stopwatch` is a 1 ns-tick high-resolution
counter. A loop that only sleeps therefore cannot hit a 10 ms deadline more precisely than about a millisecond.
Measured with the control loop running alone for 20 s, no clients:

| Scheduling | p50 deviation | p99 | p99.9 | max |
|---|---:|---:|---:|---:|
| Sleep only (`--spin-ms 0`) | 165.2 us | 1040.2 us | 3267.5 us | 3782.4 us |
| Sleep, then spin the last 2 ms (default) | 0.3 us | 5.6 us | 1608.9 us | 1609.1 us |

(Files: [`results/loop-alone-sleep-only.txt`](results/loop-alone-sleep-only.txt),
[`results/loop-alone-hybrid.txt`](results/loop-alone-hybrid.txt).) Spinning costs CPU (about 0.14 cores for the whole
server with no clients) but removes the sleep granularity. A single-run capture like this is noisy: an earlier run of
the same hybrid configuration gave p99 15.7 us. The rare 1.6 ms outliers are not code; a busy-wait calibration over
1,000 iterations also showed a worst-case overshoot of about 2 ms (3.3 ms in an earlier run), which is the
VM being descheduled. **These numbers are Linux-specific.** Windows has a different default timer tick (about
15.6 ms unless raised) and I did not run on Windows, so none of the absolute figures here should be assumed to
carry over to a Windows target.

## Requested matrix

### Machine and settings

- CPU: Intel(R) Xeon(R) Processor @ 2.10GHz
- Logical cores: 4
- OS: Ubuntu 24.04.5 LTS (X64)
- Runtime: .NET 8.0.34 (server GC: False)
- Control period: 10 ms; sensor stream: 1000 Hz; spin threshold: 2 ms
- Per run: 1.5 s warm-up, then a 15 s measurement window; 3 repetitions per configuration
- Each client: 1 plan, 4 sensors, buffer 1000 samples, own HTTP/2 connection, reads as fast as it can
- Run started (UTC): 2026-11-20T05:56:37.5633392Z
- Note: Resumed at 2026-11-20T06:10:35.0333703Z (UTC) with 46 runs already recorded; the earlier invocation had stopped early because the client load generator crashed while shutting down after a measurement window.

Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock), **B** = decoupled (lock-free ring).

#### Control-loop deviation from the 10 ms period: p50 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 0.25 (0.23-0.27) | 0.24 (0.23-0.26) | 0.99x |
| 1 | 10 Hz | 0.23 (0.22-0.24) | 0.24 (0.23-0.24) | 1.03x |
| 1 | 100 Hz | 0.22 (0.21-0.23) | 0.27 (0.23-0.36) | 1.23x |
| 1 | 1000 Hz | 0.25 (0.24-0.26) | 0.23 (0.23-0.24) | 0.94x |
| 5 | 10 Hz | 0.24 (0.22-0.25) | 0.22 (0.21-0.24) | 0.95x |
| 5 | 100 Hz | 0.25 (0.23-0.26) | 0.23 (0.23-0.24) | 0.93x |
| 5 | 1000 Hz | 0.23 (0.23-0.24) | 0.23 (0.22-0.23) | 0.98x |
| 20 | 10 Hz | 0.23 (0.23-0.24) | 0.24 (0.22-0.27) | 1.01x |
| 20 | 100 Hz | 0.27 (0.24-0.33) | 0.23 (0.22-0.24) | 0.85x |
| 20 | 1000 Hz | 0.24 (0.22-0.25) | 0.23 (0.21-0.24) | 0.95x |

#### Control-loop deviation: p99 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 163 (93.5-276) | 243 (149-345) | 1.49x |
| 1 | 10 Hz | 154 (92.8-249) | 166 (40.2-335) | 1.08x |
| 1 | 100 Hz | 122 (59.2-227) | 148 (110-185) | 1.22x |
| 1 | 1000 Hz | 111 (18.9-165) | 225 (32.1-382) | 2.03x |
| 5 | 10 Hz | 140 (34.6-349) | 367 (47.3-856) | 2.62x |
| 5 | 100 Hz | 85.8 (64.8-97.3) | 351 (84.9-811) | 4.09x |
| 5 | 1000 Hz | 180 (17.1-491) | 47.1 (23.9-73.0) | 0.26x |
| 20 | 10 Hz | 142 (45.0-311) | 72.2 (10.7-194) | 0.51x |
| 20 | 100 Hz | 145 (67.3-237) | 206 (65.9-336) | 1.42x |
| 20 | 1000 Hz | 162 (40.4-398) | 136 (6.40-391) | 0.84x |

#### Control-loop deviation: p99.9 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 3562 (2574-4131) | 4295 (907-9191) | 1.21x |
| 1 | 10 Hz | 6065 (2409-9977) | 3841 (3461-4475) | 0.63x |
| 1 | 100 Hz | 2039 (1761-2461) | 4289 (1399-8290) | 2.10x |
| 1 | 1000 Hz | 1761 (736-3728) | 3585 (619-7826) | 2.04x |
| 5 | 10 Hz | 1613 (971-2557) | 4371 (1459-9978) | 2.71x |
| 5 | 100 Hz | 3075 (1417-4814) | 4891 (1186-9963) | 1.59x |
| 5 | 1000 Hz | 4486 (688-9980) | 2262 (1932-2908) | 0.50x |
| 20 | 10 Hz | 1540 (701-2525) | 1665 (474-3803) | 1.08x |
| 20 | 100 Hz | 2079 (1648-2493) | 5401 (2879-9982) | 2.60x |
| 20 | 1000 Hz | 1675 (670-3569) | 3517 (1014-6515) | 2.10x |

#### Control-loop deviation: max (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 3583 (2574-4193) | 4295 (907-9191) | 1.20x |
| 1 | 10 Hz | 7266 (2410-13444) | 3842 (3461-4478) | 0.53x |
| 1 | 100 Hz | 2374 (1897-2763) | 4290 (1399-8291) | 1.81x |
| 1 | 1000 Hz | 1762 (738-3729) | 3585 (619-7826) | 2.04x |
| 5 | 10 Hz | 1613 (972-2558) | 5694 (1549-13854) | 3.53x |
| 5 | 100 Hz | 3076 (1418-4814) | 13858 (1186-36863) | 4.51x |
| 5 | 1000 Hz | 5368 (689-12624) | 2262 (1932-2908) | 0.42x |
| 20 | 10 Hz | 1541 (701-2528) | 1665 (474-3803) | 1.08x |
| 20 | 100 Hz | 2080 (1649-2493) | 5456 (2879-10147) | 2.62x |
| 20 | 1000 Hz | 1675 (671-3569) | 3517 (1014-6515) | 2.10x |

#### Time inside Publish() per iteration: p99 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 9.65 (2.99-20.7) | 8.79 (2.34-20.3) | 0.91x |
| 1 | 10 Hz | 9.65 (3.67-21.4) | 9.03 (3.84-19.1) | 0.94x |
| 1 | 100 Hz | 14.0 (3.71-34.4) | 2.22 (2.20-2.24) | 0.16x |
| 1 | 1000 Hz | 5.72 (3.30-9.12) | 5.15 (2.32-10.6) | 0.90x |
| 5 | 10 Hz | 7.22 (2.84-15.2) | 5.95 (2.04-13.7) | 0.82x |
| 5 | 100 Hz | 6.20 (2.59-12.3) | 2.96 (1.90-4.89) | 0.48x |
| 5 | 1000 Hz | 3.68 (3.58-3.82) | 4.90 (2.15-10.4) | 1.33x |
| 20 | 10 Hz | 6.94 (4.03-12.4) | 6.73 (2.32-15.4) | 0.97x |
| 20 | 100 Hz | 3.85 (3.66-4.06) | 2.23 (2.10-2.41) | 0.58x |
| 20 | 1000 Hz | 6.34 (3.52-11.9) | 2.15 (2.04-2.23) | 0.34x |

#### Samples delivered per second (all clients, server-side count)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 1 | 10 Hz | 10.00 (10.00-10.00) | 10.00 (10.00-10.00) | 1.00x |
| 1 | 100 Hz | 100.0 (99.9-100) | 100.0 (100.0-100.0) | 1.00x |
| 1 | 1000 Hz | 1000 (1000-1000) | 1000 (1000-1000) | 1.00x |
| 5 | 10 Hz | 50.0 (50.0-50.0) | 50.0 (50.0-50.0) | 1.00x |
| 5 | 100 Hz | 500 (500-500) | 500 (500-500) | 1.00x |
| 5 | 1000 Hz | 5000 (5000-5000) | 5000 (4999-5000) | 1.00x |
| 20 | 10 Hz | 200 (200-200) | 200 (200-200) | 1.00x |
| 20 | 100 Hz | 2000 (2000-2001) | 2000 (2000-2001) | 1.00x |
| 20 | 1000 Hz | 19999 (19999-20000) | 19999 (19999-20000) | 1.00x |

#### Samples dropped per second (overflow + upstream + discarded)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 1 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 1 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 1 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |

#### Server process CPU (cores busy)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 0.14 (0.14-0.15) | 0.17 (0.16-0.17) | 1.16x |
| 1 | 10 Hz | 0.16 (0.15-0.17) | 0.17 (0.17-0.18) | 1.08x |
| 1 | 100 Hz | 0.17 (0.17-0.18) | 0.19 (0.19-0.19) | 1.10x |
| 1 | 1000 Hz | 0.21 (0.19-0.23) | 0.20 (0.19-0.20) | 0.96x |
| 5 | 10 Hz | 0.17 (0.17-0.18) | 0.17 (0.17-0.18) | 1.01x |
| 5 | 100 Hz | 0.23 (0.22-0.24) | 0.21 (0.20-0.21) | 0.91x |
| 5 | 1000 Hz | 0.32 (0.31-0.32) | 0.22 (0.21-0.23) | 0.70x |
| 20 | 10 Hz | 0.21 (0.20-0.22) | 0.18 (0.17-0.18) | 0.85x |
| 20 | 100 Hz | 0.33 (0.32-0.36) | 0.24 (0.23-0.24) | 0.71x |
| 20 | 1000 Hz | 0.55 (0.54-0.56) | 0.26 (0.25-0.27) | 0.47x |

#### GC pause time during the window (ms)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 0 | - | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 1 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 1 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 1 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 5 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 10 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 100 Hz | 4.13 (0.00-7.81) | 2.60 (0.00-7.81) | 0.63x |
| 20 | 1000 Hz | 1.64 (0.00-4.93) | 0.00 (0.00-0.00) | 0.00x |

#### Client load-generator CPU (cores busy)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 1 | 10 Hz | 0.04 (0.04-0.04) | 0.04 (0.04-0.04) | 1.05x |
| 1 | 100 Hz | 0.06 (0.06-0.06) | 0.06 (0.06-0.06) | 1.02x |
| 1 | 1000 Hz | 0.07 (0.07-0.07) | 0.07 (0.07-0.07) | 1.01x |
| 5 | 10 Hz | 0.05 (0.05-0.06) | 0.05 (0.05-0.06) | 0.93x |
| 5 | 100 Hz | 0.11 (0.10-0.12) | 0.09 (0.09-0.09) | 0.80x |
| 5 | 1000 Hz | 0.12 (0.12-0.12) | 0.09 (0.09-0.10) | 0.78x |
| 20 | 10 Hz | 0.08 (0.07-0.08) | 0.06 (0.06-0.06) | 0.79x |
| 20 | 100 Hz | 0.19 (0.18-0.22) | 0.11 (0.11-0.12) | 0.59x |
| 20 | 1000 Hz | 0.18 (0.17-0.18) | 0.14 (0.13-0.14) | 0.76x |

#### Pooled over all plan rates, by client count

Each cell pools every run with that client count (3 repetitions x number of rates). Lower is better.

| Clients | Runs per design | Metric | A mean | A median | B mean | B median |
|---:|---:|---|---:|---:|---:|---:|
| 0 | 3 / 3 | deviation p99 (us) | 163 | 120 | 243 | 237 |
| 0 | 3 / 3 | deviation max (us) | 3583 | 3982 | 4295 | 2789 |
| 0 | 3 / 3 | server CPU (cores) | 0.14 | 0.14 | 0.17 | 0.17 |
| 1 | 9 / 9 | deviation p99 (us) | 129 | 122 | 180 | 150 |
| 1 | 9 / 9 | deviation max (us) | 3801 | 2462 | 3906 | 3461 |
| 1 | 9 / 9 | server CPU (cores) | 0.18 | 0.17 | 0.19 | 0.19 |
| 5 | 9 / 9 | deviation p99 (us) | 135 | 64.8 | 255 | 84.9 |
| 5 | 9 / 9 | deviation max (us) | 3352 | 2558 | 7271 | 1947 |
| 5 | 9 / 9 | server CPU (cores) | 0.24 | 0.22 | 0.20 | 0.20 |
| 20 | 9 / 9 | deviation p99 (us) | 150 | 69.3 | 138 | 65.9 |
| 20 | 9 / 9 | deviation max (us) | 1765 | 1649 | 3546 | 3021 |
| 20 | 9 / 9 | server CPU (cores) | 0.37 | 0.33 | 0.22 | 0.24 |

Sequence-order violations seen by clients across all runs: 0 (runs affected: 0).

## Extension: 50 and 100 clients (not part of the requested matrix)

Because nothing in the requested matrix dropped a sample or showed a design effect, I ran two heavier
configurations to look for where the designs start to degrade: 50 and 100 clients, each streaming one 1 kHz plan
(50,000 and 100,000 samples/s in total), 3 repetitions each. Same method, same machine.

#### Control-loop deviation from the 10 ms period: p50 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 0.23 (0.21-0.24) | 0.25 (0.20-0.34) | 1.12x |
| 100 | 1000 Hz | 0.24 (0.23-0.24) | 0.23 (0.22-0.23) | 0.96x |

#### Control-loop deviation: p99 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 48.9 (18.0-74.8) | 37.7 (17.2-73.3) | 0.77x |
| 100 | 1000 Hz | 111 (91.0-129) | 79.5 (31.0-176) | 0.72x |

#### Control-loop deviation: p99.9 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 9296 (7952-9972) | 12712 (862-35903) | 1.37x |
| 100 | 1000 Hz | 18856 (1854-32873) | 16046 (4744-33431) | 0.85x |

#### Control-loop deviation: max (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 21628 (7953-33257) | 12784 (862-36121) | 0.59x |
| 100 | 1000 Hz | 24502 (1854-37279) | 26207 (4744-38566) | 1.07x |

#### Time inside Publish() per iteration: p99 (us)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 6.69 (3.52-9.01) | 12.6 (9.63-16.2) | 1.88x |
| 100 | 1000 Hz | 3.80 (3.35-4.10) | 8.61 (1.88-12.6) | 2.27x |

#### Samples delivered per second (all clients, server-side count)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 49996 (49993-49998) | 49998 (49998-49998) | 1.00x |
| 100 | 1000 Hz | 99997 (99996-99998) | 99996 (99994-99996) | 1.00x |

#### Samples dropped per second (overflow + upstream + discarded)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 100 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |

#### Server process CPU (cores busy)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 0.89 (0.86-0.93) | 0.33 (0.31-0.35) | 0.37x |
| 100 | 1000 Hz | 1.26 (1.23-1.29) | 0.42 (0.41-0.43) | 0.33x |

#### GC pause time during the window (ms)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 34.0 (17.8-48.4) | 37.0 (8.50-91.7) | 1.09x |
| 100 | 1000 Hz | 63.1 (22.6-88.3) | 59.5 (22.9-90.7) | 0.94x |

#### Client load-generator CPU (cores busy)

| Clients | Rate/plan | A: coupled | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|
| 50 | 1000 Hz | 0.23 (0.23-0.24) | 0.18 (0.17-0.19) | 0.79x |
| 100 | 1000 Hz | 0.28 (0.27-0.28) | 0.26 (0.25-0.27) | 0.93x |

#### Pooled over all plan rates, by client count

Each cell pools every run with that client count (3 repetitions x number of rates). Lower is better.

| Clients | Runs per design | Metric | A mean | A median | B mean | B median |
|---:|---:|---|---:|---:|---:|---:|
| 50 | 3 / 3 | deviation p99 (us) | 48.9 | 53.9 | 37.7 | 22.7 |
| 50 | 3 / 3 | deviation max (us) | 21628 | 23674 | 12784 | 1369 |
| 50 | 3 / 3 | server CPU (cores) | 0.89 | 0.87 | 0.33 | 0.32 |
| 100 | 3 / 3 | deviation p99 (us) | 111 | 113 | 79.5 | 31.2 |
| 100 | 3 / 3 | deviation max (us) | 24502 | 34374 | 26207 | 35310 |
| 100 | 3 / 3 | server CPU (cores) | 1.26 | 1.26 | 0.42 | 0.42 |

Sequence-order violations seen by clients across all runs: 0 (runs affected: 0).

## Where and why each design degrades

I want to be careful here: what follows separates what the data shows from what I think explains it.

**What the data shows**

1. Up to 20 clients, neither design degraded the control loop beyond the machine's own noise (the 0-client rows).
2. The coupled design's CPU cost grows with the number of active plans; the decoupled design's grows much more slowly
   (see "Server process CPU" and the pooled table). This is consistent with the structure: A has one polling reader
   thread per plan, each taking the shared lock about 1,000 times a second at 1 kHz, so 20 plans means roughly 20,000
   lock acquisitions per second against the control loop's 100; B has one dispatcher thread however many plans exist.
3. At 50 and 100 clients, runs with large worst-case deviations (20 to 38 ms) occurred in both designs, and the
   GC-pause column shows 8.5 to 91.7 ms of GC pause per window at that load, against at most 7.8 ms per window
   at 20 clients or fewer (and none in any run of 8 of the 10 requested configurations). The runs with the smallest GC time (for example B at 50 clients, repetition 2: 8.5 ms) also had the
   smallest worst case (862 us).

**What I think explains it (not proven)**

- *The coupled design's lock did not hurt at these loads* because the critical section is a few microseconds long and
  the machine had spare cores. The failure mode I would expect from design A is lock-holder preemption: a reader that
  is descheduled while holding the lock stalls the control loop for a scheduler quantum, and that gets more likely as
  the machine is oversubscribed. I did not drive the machine hard enough to see it (the server plus load generator used
  about 1.5 of 4 cores at the heaviest point), so I cannot say where A breaks.
- *The tens-of-milliseconds worst cases at 50 and 100 clients look more like runtime effects than lock effects.* The
  .NET garbage collector has to suspend managed threads to collect, and the control loop is a managed thread in
  both designs. The gRPC and protobuf path allocates, and it runs the same way under A and B. Decoupling the
  control loop from the *locks* does not decouple it from the *runtime*. This is consistent with the numbers but I did
  not isolate it (for example by comparing workstation, server and concurrent GC settings, or by allocation-free
  serialization), so treat it as a hypothesis. With only 12 runs, and a correlation I eyeballed from the per-run
  table, it is not a finding.
- *B's own costs:* data reaches clients through a poll (up to about 1 ms plus scheduling delay) rather than a wake-up;
  the ring has a fixed capacity (8,192 samples, about 8 s at 1 kHz) beyond which new samples are lost and counted;
  and one dispatcher thread serves all plans, so a very large plan count would eventually saturate it. None of these
  was reached here.
- *An unexplained result:* time spent inside `Publish()` was lower for B in the 20-client rows (p99 2.15 vs 6.34 us at
  20 x 1 kHz, non-overlapping ranges) but higher in the 50 and 100 client rows (12.6 vs 6.69 us, and 8.61 vs 3.80 us).
  These are microseconds against a 10,000 us period, so they do not explain any jitter, but I do not know why B's
  advantage reverses. One candidate is that my ring does not pad its head and tail indices onto separate cache lines,
  so producer and consumer share a line. I did not test that.

## Limitations

- **One machine, and a noisy one:** a shared 4-vCPU Xeon VM at 2.1 GHz running Linux, with no real-time kernel, no
  isolated cores, and no way to see what the hypervisor was doing. The 0-client rows show that noise directly.
  I did not try to raise thread priority beyond a best-effort request, which a non-privileged Linux process
  probably cannot get; I did not verify whether it took effect.
- **Clients share the server's cores.** The load generator runs as a separate process but on the same 4 vCPUs, over
  loopback, so this is not a network measurement and the clients compete with the server for CPU.
- **Small samples.** 3 repetitions per configuration, reported as mean and min-max; I did not run significance tests. A
  15 s window at 10 ms is 1,500 iterations, so a window's p99 is its 15th-worst value, and its p99.9 and max are
  almost the same number. The p99.9 and max columns are the noisiest in the tables.
- **The benchmark never exercised the overflow policy.** All clients kept up. Drop-oldest behaviour, the
  delivered + dropped = produced accounting, and "the control loop does not wait on a stalled client" are checked in the
  automated tests (with deliberately stalled clients), not in the benchmark numbers.
- **Linux only.** See the timer section. Equipment control software on Windows would behave differently at the timer
  level, and I have no data for it.
- **The coupled design is the careful version** (see above), so the A vs B comparison is a lower bound on how much
  decoupling could matter, not a typical case.
- **The first invocation of the benchmark stopped after 46 of the 60 runs** because my load generator crashed while
  shutting down after a measurement window (it treated gRPC's "request aborted" on cancellation as an error). The
  runs already recorded were unaffected. I fixed the client and re-invoked with `--resume`, which skips completed runs
  and continues in the same order; the note is recorded in `results/benchmark.json`. The remaining 14 runs were
  measured right after the restart, on the same code apart from the client fix.

## Reproduce

```bash
dotnet build -c Release
dotnet test -c Release
```

```bash
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll timer
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll loop --seconds 20 --spin-ms 2
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll loop --seconds 20 --spin-ms 0
```

```bash
# Requested matrix: 2 designs x (0 clients + 3 client counts x 3 rates) x 3 repetitions, 15 s windows (about 20 minutes)
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --out results/benchmark.json
```

```bash
# Extension: heavier load (about 5 minutes)
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll bench --seconds 15 --reps 3 --clients 50,100 --rates 1000 --out results/stress.json
```

```bash
# Render tables from the recorded data
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll report --in results/benchmark.json --out results/tables.md
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll report --in results/stress.json --out results/stress-tables.md
```

Run it on an otherwise idle machine, and stop any background build servers first (`dotnet build-server shutdown`);
I found several idle compiler processes left over from building and shut them down before measuring. If a run is
interrupted, add `--resume` to continue it.
