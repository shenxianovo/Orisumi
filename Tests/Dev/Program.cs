if (FixtureProgram.IsFixture) return await FixtureTool.Run(args);

await Dispatch(args, new()
{
    ["Instance"] = _ => InstanceChecks.Run(),
    ["MigrateV8"] = Sync(MigrateV8Checks.Run),
    ["OnCommand"] = _ => OnCommandChecks.Run(),
    ["SourceLauncher"] = SourceLauncherChecks.Run,
#if MacOS
    ["MacOSInstance"] = _ => MacOSInstanceChecks.Run(),
#endif
});
return 0;
