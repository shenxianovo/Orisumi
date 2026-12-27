await Dispatch(args, new()
{
    ["WindowsApp"] = _ => WindowsAppChecks.Run(),
});
