if (args is ["migrate"]) return await SqlObserver.Cli.ContainerMigrationHost.RunAsync().ConfigureAwait(false);
return args is ["dev-bootstrap"]
    ? await SqlObserver.Cli.DevelopmentPostgreSqlBootstrapHost.RunAsync().ConfigureAwait(false)
    : await SqlObserver.Cli.LabPostgreSqlMigrationHost.RunAsync(args).ConfigureAwait(false);
