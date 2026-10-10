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

			Clio.ArgumentParser argumentParser = new();
			Clio.IOptionArgument<string> scriptsDirectoryArgument = argumentParser.AddRequiredStringOption( "scripts-directory", description: "The directory containing the scripts" );
			Clio.IVerbArgument hugoDebugVerb = argumentParser.AddVerb( "hugo-debug", description: "launches hugo to build and serve the debug build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				fixCurrentDirectory( scriptsDirectoryArgument );
				Helpers.Do_michael_gr_hugo_debug();
			} );
			Clio.IVerbArgument hugoPublishVerb = argumentParser.AddVerb( "hugo-publish", description: "launches hugo to build the release build of the blog", argumentParser =>
			{
				if( !argumentParser.TryParse() )
					return;
				fixCurrentDirectory( scriptsDirectoryArgument );
				Helpers.Do_michael_gr_hugo_publish();
			} );
			if( !argumentParser.TryParse( arguments ) )
				return -1;

			return 0;
		} );
	}

	static void fixCurrentDirectory( Clio.IOptionArgument<string> scriptsDirectoryArgument )
	{
		//string scriptsDirectory = @"D:\Personal\digital-garden\obsidian\blog.michael.gr";
		//when we are launched from a script launched by obsidian, the current directory is the directory of the script; 
		//however, when we are launched from Visual Studio, the current directory is the root of the repository.
		//So, we pass the scripts directory as an argument and switch to it.
#pragma warning disable RS0030 // Do not use banned APIs
		string scriptsDirectoryPath = scriptsDirectoryArgument.Value;
		if( !SysIo.Directory.Exists( scriptsDirectoryPath ) )
			throw new Sys.ArgumentException( $"The specified scripts directory '{scriptsDirectoryPath}' does not exist." );
		SysIo.Directory.SetCurrentDirectory( scriptsDirectoryPath );
#pragma warning restore RS0030 // Do not use banned APIs
	}
}
