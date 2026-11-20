### Machine and settings

- CPU: Intel(R) Xeon(R) Processor @ 2.10GHz
- Logical cores: 4
- OS: Ubuntu 24.04.5 LTS (X64)
- Runtime: .NET 8.0.34 (server GC: False)
- Control period: 10 ms; sensor stream: 1000 Hz; spin threshold: 2 ms
- Per run: 1.5 s warm-up, then a 15 s measurement window; 3 repetitions per configuration
- Each client: 1 plan, 4 sensors, buffer 1000 samples, own HTTP/2 connection, reads as fast as it can
- Run started (UTC): 2026-11-20T06:16:46.5918701Z

Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock), **B** = decoupled (lock-free ring).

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

