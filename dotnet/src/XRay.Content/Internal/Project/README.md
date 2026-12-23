# Microsoft Project readers

The reading of `.mpp`/`.mpt` and `.mpx` files derives from **OfficeIMO.Project**, part of OfficeIMO by Evotec
(MIT, see `LICENSE` in this folder).

- Source: <https://github.com/EvotecIT/OfficeIMO>, commit `003227ce422dcc782885ea15f8569a3ec8399dc4`, folder
  `Sources/OfficeIMO.Project/`.
- `MppValue.cs`, `MppTable.cs`, `MppTable.Legacy8.cs`, `MppReader.cs` from `Native/ProjectNativeValue.cs`,
  `ProjectNativeProfile.cs`, `ProjectNativeTable.cs`, `ProjectNativeTable.Legacy8.cs`, `ProjectNativeCodec.cs`,
  `ProjectNativeCodec.Tasks.cs`, `ProjectNativeCodec.Resources.cs`, `ProjectNativeCodec.Metadata.cs`,
  `ProjectNativeNotes.cs`.
- `MpxReader.cs` from `Mpx/ProjectMpxRecords.cs`, `ProjectMpxCodec.cs`, `ProjectMpxCodec.Entities.cs`,
  `ProjectMpxFields.cs`, `ProjectMpxValues.cs`.
- `MspdiReader.cs`, `ProjectPlan.cs` and `RtfPlainText.cs` were written here.

**What was left out:** writing, scheduling, calendars, costs, baselines, custom fields, views, and everything that
exists so that a file can be saved again unchanged. The compound file, RTF and code page readers are this package's own.

**What was changed:** the original refuses a file when anything in it could not be written back exactly. A reader for text
has no such need, so a part it does not know is skipped and the rest is read. A value that points outside its stream is
counted and reported as a warning. The dates and duration of a manually scheduled task come from their own fields. Found by
comparing with MPXJ, which was run as a program outside this repository; no code or table of it was used.
