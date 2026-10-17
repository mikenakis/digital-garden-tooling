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
			// TODO: restore this call once MikeNakis.Kit is properly fixed. With MikeNakis.Kit coming from its NuGet
			//   package (built on Linux), `StartupProjectDirectory.MakeRelative()` receives Kit's own source paths like
			//   `/home/runner/work/MikeNakis.Kit/MikeNakis.Kit/MikeNakis.Kit/StartupProjectDirectory.cs`, which on Windows
			//   are rooted but not fully qualified, so the assertion in `FileSystemPath.IsAbsolute()` fails.
			//StartupProjectDirectory.Initialize();

			DirectoryPath workingDirectory = DotNetHelpers.GetWorkingDirectoryPath();
			Sys.Console.WriteLine( $"INFO: Current directory: '{workingDirectory}'" );
			Sys.Console.WriteLine( $"INFO: Arguments: [{string.Join( ", ", arguments )}]" );

			Clio.ArgumentParser argumentParser = new();
			Clio.IOptionArgument<string> digitalGardenDirectoryArgument = argumentParser.AddRequiredStringOption( "digital-garden-directory", description: "The digital garden directory" );
			Clio.IVerbArgument hugoDebugVerb = argumentParser.AddVerb( "hugo-debug", description: "launches hugo to build and serve the debug build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				DirectoryPath digitalGardenDirectoryPath = DirectoryPath.FromAbsoluteOrRelativePath( digitalGardenDirectoryArgument.Value, workingDirectory );
				Helpers.Do_michael_gr_hugo_debug( digitalGardenDirectoryPath );
			} );
			Clio.IVerbArgument hugoPublishVerb = argumentParser.AddVerb( "hugo-publish", description: "launches hugo to build the release build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				DirectoryPath digitalGardenDirectoryPath = DirectoryPath.FromAbsoluteOrRelativePath( digitalGardenDirectoryArgument.Value, workingDirectory );
				Helpers.Do_michael_gr_hugo_publish( digitalGardenDirectoryPath );
			} );
			if( !argumentParser.TryParse( arguments ) )
				return -1;

			return 0;
		} );
	}
}
