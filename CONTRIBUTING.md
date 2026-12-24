# Contributing

Bug reports and pull requests are welcome.

- **Bugs:** open an issue with your system, the version (Settings, About), the formats involved and the day's log (Settings, Open log folder). Logs contain file names; remove anything you'd rather not share. Attach a sample file only if it holds nothing private.
- **Security problems:** see [SECURITY.md](SECURITY.md) instead of opening an issue.

## Working on the code

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). FFmpeg (on `PATH`) and LibreOffice are optional; tests that need them are skipped without them. The packaging scripts fetch the FFmpeg that ships with the app. To use that one on Windows, run `packaging\windows\get-ffmpeg.ps1 -Destination artifacts\ffmpeg\win-x64` and set `CU_TEST_FFMPEG` to the full path of the `bin` folder in it.

```bash
dotnet test
dotnet run --project src/ConvertUltimator.App -- --demo
```

- A converter implements `IConverter`: it says which pairs it can do, reads the original and writes to the temporary file it is given. `ConversionEngine` picks the converter, runs jobs side by side, and saves results without overwriting anything.
- Every pair a converter offers needs a test that looks at the result, not only at whether a file exists. Tests make their own sample files.
- File names are always passed as separate arguments, never inside a shell command.
