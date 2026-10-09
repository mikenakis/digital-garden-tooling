namespace Scripting;

using MikeNakis.Clio.Extensions;
using MikeNakis.Kit;
using Clio = MikeNakis.Clio;
using Sys = System;
using SysIo = System.IO;

public sealed class ScriptsMain
{
	public static void Main( string[] arguments )
	{
		MikeNakis.Console.ConsoleHelpers.Run( false, () =>
		{
			StartupProjectDirectory.Initialize();

			Sys.Console.WriteLine( $"INFO: Current directory: '{DotNetHelpers.GetWorkingDirectoryPath()}'" );
			Sys.Console.WriteLine( $"INFO: Arguments: [{string.Join( ", ", arguments )}]" );

			//when a script is launched from within obsidian, the current directory is the directory of the script, so
			//switch to it.
			string scriptsDirectory = @"D:\Personal\digital-garden\obsidian\blog.michael.gr";
#pragma warning disable RS0030 // Do not use banned APIs
			SysIo.Directory.SetCurrentDirectory( scriptsDirectory );
#pragma warning restore RS0030 // Do not use banned APIs

			Clio.ArgumentParser argumentParser = new();
			Clio.IVerbArgument hugoDebugVerb = argumentParser.AddVerb( "hugo-debug", description: "launches hugo to build and serve the debug build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_debug();
			} );
			Clio.IVerbArgument hugoPublishVerb = argumentParser.AddVerb( "hugo-publish", description: "launches hugo to build the release build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				Helpers.Do_michael_gr_hugo_publish();
			} );
			if( !argumentParser.TryParse( arguments ) )
				return -1;

			return 0;
		} );
	}
}
