await Dispatch(args, new()
{
    ["VizService"] = _ => VizServiceChecks.Run(),
});
