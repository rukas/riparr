using Riparr.Eval;

// riparr-eval - run Riparr's disc analysis and AI identification against any disc or folder of rips,
// without the web UI, and write a report a person (report.md) or an AI (report.json) can read.
//
//   riparr-eval capture --drive 1 --root E:\ --out fixtures\dennis
//   riparr-eval run --rips "C:\rips\Movie" --robot fixtures\dennis\robot.min20.txt --root E:\ --ai --out out\dennis
//
// See README.md next to this file for every option.

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage.Text);
    return 0;
}

var options = Args.Parse(args.Skip(1));
try
{
    return args[0] switch
    {
        "capture" => await CaptureCommand.RunAsync(options),
        "run" => await RunCommand.RunAsync(options),
        _ => Fail($"Unknown command '{args[0]}'.\n\n{Usage.Text}"),
    };
}
catch (ArgumentException ex)
{
    return Fail(ex.Message);
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}
