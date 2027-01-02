await Dispatch(args, new()
{
    ["VizService"] = _ => VizServiceChecks.Run(),
    ["Map"] = _ => MapChecks.Run(),
    ["Places"] = _ => PlacesChecks.Run(),
});
