# Garbled received lines are dropped, never cleaned — 2026-12-31

**Decision:** `Machine` drops a received line that is not printable ASCII, logs it, and raises
`Constants.ErrorGarbledLine`. `ParseProbe` and `GrblCodeTranslator` never throw on the receive
thread.

**Why:** a line is matched to its command by queue order (`machine → GRBL` v4). A line cleaned
of noise can read as `ok`; coppercli then counts as answered a line GRBL never answered, and
can overfill GRBL's buffer. A dropped line costs at most a timeout. An exception on the receive thread stops
all reading.

**Dead end:** stripping non-printable characters and parsing the rest (rejected under **Why**).

**Follow-up, same day:** the same review found four more holes in the receive path, now closed:
- A line longer than `Constants.MaxReceivedLineLength` is dropped the same way.
  `BoundedLineReader` never holds more than one character past the limit, so a long line
  cannot grow memory or reach `StatusEx`, whose backtracking is quadratic in the line's
  length. That parse runs on the thread that also writes Stop.
- Every number read from GRBL goes through `GrblNumber`, which refuses NaN, Infinity, an
  exponent, and digits that overflow a double. `Vector3.Parse` uses it; it has no other
  callers. A setting with no finite value is dropped as garbled.
- `serial_traffic.log` is written to `Constants.LogDirectory`, the folder `coppercli.log` uses.
- `Program.IsTakeoverNotice` honors the proxy's "Force disconnect:" line only when
  `AppState.IsNetworkConnection`, and the terminal disconnects, stopping a busy machine,
  before it exits.

**Touches:** interface `machine → GRBL` v7, `coppercli.Core/Communication/Machine.cs`,
`Constants.ErrorGarbledLine`, `GrblCodeTranslator`, `FakeGrbl.SimulateForeignLine`.
