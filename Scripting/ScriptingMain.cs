namespace Scripting;

using MikeNakis.Clio.Extensions;
using MikeNakis.Kit;
using MikeNakis.Kit.FileSystem;
using Clio = MikeNakis.Clio;
using Sys = System;

public sealed class ScriptsMain
{
	public static void Main( string[] arguments )
	{
		MikeNakis.Console.ConsoleHelpers.Run( false, () =>
		{
			StartupProjectDirectory.Initialize();

			Sys.Console.WriteLine( $"INFO: Current directory: '{DotNetHelpers.GetWorkingDirectoryPath()}'" );
			Sys.Console.WriteLine( $"INFO: Arguments: [{string.Join( ", ", arguments )}]" );

			Clio.ArgumentParser argumentParser = new();
			Clio.IOptionArgument<string> digitalGardenDirectoryArgument = argumentParser.AddRequiredStringOption( "digital-garden-directory", description: "The digital garden directory" );
			Clio.IVerbArgument hugoDebugVerb = argumentParser.AddVerb( "hugo-debug", description: "launches hugo to build the debug build of the blog and serve it", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_debug( getDigitalGardenDirectoryPath( digitalGardenDirectoryArgument ) );
			} );
			Clio.IVerbArgument hugoSnapshotVerb = argumentParser.AddVerb( "hugo-snapshot", description: "launches hugo to build the debug build of the blog once, without serving it", argumentParser =>
			{
				Clio.IOptionArgument<string> destinationArgument = argumentParser.AddRequiredStringOption( "destination", description: "The directory to build into" );
				Clio.IOptionArgument<string> baseUrlArgument = argumentParser.AddRequiredStringOption( "base-url", description: "The URL at which the build will be served" );
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_snapshot( getDigitalGardenDirectoryPath( digitalGardenDirectoryArgument ), DirectoryPath.FromAbsoluteOrRelativePath( destinationArgument.Value, DotNetHelpers.GetWorkingDirectoryPath() ), baseUrlArgument.Value );
			} );
			Clio.IVerbArgument hugoBuildVerb = argumentParser.AddVerb( "hugo-build", description: "launches hugo to build the release build of the blog without pushing it to production", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_build( getDigitalGardenDirectoryPath( digitalGardenDirectoryArgument ) );
			} );
			Clio.IVerbArgument hugoPublishVerb = argumentParser.AddVerb( "hugo-publish", description: "launches hugo to build the release build of the blog and push it to production", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_publish( getDigitalGardenDirectoryPath( digitalGardenDirectoryArgument ) );
			} );
			if( !argumentParser.TryParse( arguments ) )
				return -1;

			return 0;
		} );
	}

	static DirectoryPath getDigitalGardenDirectoryPath( Clio.IOptionArgument<string> digitalGardenDirectoryArgument )
	{
		return DirectoryPath.FromAbsoluteOrRelativePath( digitalGardenDirectoryArgument.Value, DotNetHelpers.GetWorkingDirectoryPath() );
	}
}
