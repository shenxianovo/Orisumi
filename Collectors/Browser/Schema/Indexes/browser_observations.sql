CREATE INDEX tab_observations_by_session ON tab_observations(browser_session,observation_id);
CREATE INDEX browser_runs_by_profile ON browser_runs(profile_id,run_id);
