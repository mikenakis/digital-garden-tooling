using MikeNakis.Kit;
using MikeNakis.Kit.FileSystem;
using static MikeNakis.Kit.GlobalStatics;
using Sys = System;
using SysDiag = System.Diagnostics;
using SysIo = System.IO;

static class Helpers
{
	public static T RunSafe<T>( Sys.Func<T> function )
	{
		try
		{
			return function.Invoke();
		}
		catch( Sys.Exception exception )
		{
			Sys.Console.WriteLine( $"ERROR: {exception.GetType()}: {exception.ToString()}" );
			Pause();
			Sys.Environment.Exit( -1 );
			return default;
		}
	}

	public static void RunSafe( Sys.Action action )
	{
		RunSafe( () =>
		{
			action.Invoke();
			return 0;
		} );
	}

	static DirectoryPath getDigitalGardenDirectoryPath()
	{
		//NOTE: when a script is launched from within obsidian, the current directory is the directory of the script.
		Sys.Console.WriteLine( $"INFO: Current directory: '{DotNetHelpers.GetWorkingDirectoryPath()}'" );
		DirectoryPath digitalGardenDirectoryPath = DotNetHelpers.GetWorkingDirectoryPath()?.GetParent()?.GetParent() ?? throw new AssertionFailureException();
		Assert( digitalGardenDirectoryPath.GetDirectoryName() == "digital-garden" );
		return digitalGardenDirectoryPath;
	}

	static string getHugoCommonArguments( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath )
	{
		return ""
			// + " --panicOnWarning" // panic on first WARNING log PEARL: hugo does not offer the ability to print messages, so if we want to print anything it has to be a warning, so we cannot panic on them.
			// + " --printPathWarnings" // print warnings on duplicate target paths etc. PEARL: cannot use because these warnings keep randomly popping up.
			// + " --printUnusedTemplates" // print warnings on unused templates. PEARL: cannot use because the stack theme issues such a warning.
			+ " --printI18nWarnings" // print missing translations
			+ " --buildFuture" // include content with publish date in the future
			+ " --gc" // enable to run some cleanup tasks (remove unused cache files) after the build
			+ " --cleanDestinationDir" // remove files from destination not found in static directories
			+ " --logLevel info" // log level (debug|info|warn|error)
			+ $" --themesDir \"{digitalGardenDirectoryPath.Directory( "hugo-themes" )}\""
			+ $" --source \"{digitalGardenDirectoryPath.RelativeDirectory( "obsidian/blog.michael.gr/hugo-files" )}\""
			// PEARL: these directories are relative to the configuration file, even when specified from the
			// command-line and the current directory is elsewhere.
			+ $" --destination \"{destinationDirectoryPath}\""
			+ $" --contentDir \"{digitalGardenDirectoryPath.RelativeDirectory( "obsidian/blog.michael.gr/content" )}\"";
	}

	public static void Do_michael_gr_hugo_debug()
	{
		DirectoryPath digitalGardenDirectoryPath = getDigitalGardenDirectoryPath();
		DirectoryPath destinationDirectoryPath = digitalGardenDirectoryPath.Directory( "michael.gr-hugo-debug" );

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "server"
			+ " --disableFastRender"
			+ " --navigateToChanged"
			+ " --buildDrafts" // include content marked as draft
			+ " --buildExpired" // include expired content
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath ) );
	}

	public static void Do_michael_gr_hugo_publish()
	{
		DirectoryPath digitalGardenDirectoryPath = getDigitalGardenDirectoryPath();
		DirectoryPath destinationDirectoryPath = digitalGardenDirectoryPath.Directory( "michael.gr-hugo-publish" );

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "build"
			+ $" --baseURL https://blog2.michael.gr" // hostname (and path) to the root, e.g. https://spf13.com/
			+ " --minify" // minify any supported output format (HTML, XML etc.)
			+ " --ignoreCache" // ignores the cache directory
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath ) );

		Sys.Console.WriteLine( "Staging..." );
		exec( destinationDirectoryPath, "git", "add ." );
		Sys.Console.WriteLine( "Committing..." );
		int exitCode = tryExec( destinationDirectoryPath, "git", "commit --quiet --message=\"single-click-commit\"" );
		if( exitCode != 0 )
		{
			Sys.Console.WriteLine( $"exit code {exitCode}" );
		}
		else
		{
			Sys.Console.WriteLine( "Pushing..." );
			exec( destinationDirectoryPath, "git", "push --quiet" );
		}

		Sys.Console.Write( "Press any key to terminate: " );
		Sys.Console.Read();
	}

	static int tryExec( DirectoryPath workingDirectoryPath, string command, string arguments )
	{
		SysDiag.ProcessStartInfo startInfo = new SysDiag.ProcessStartInfo( command, arguments );
		startInfo.WorkingDirectory = workingDirectoryPath.Path;
		using( SysDiag.Process process = new SysDiag.Process() )
		{
			process.StartInfo = startInfo;
			if( !process.Start() )
				throw new SysIo.IOException();
			process.WaitForExit();
			return process.ExitCode;
		}
	}

	static void exec( DirectoryPath workingDirectoryPath, string command, string arguments )
	{
		int exitCode = tryExec( workingDirectoryPath, command, arguments );
		if( exitCode != 0 )
			throw new ApplicationException( $"The command '{command}' returned {exitCode} in directory '{workingDirectoryPath}'" );
	}

	public static void Pause()
	{
		Sys.Console.Write( "Press [Enter] to terminate: " );
		Sys.Console.ReadLine();
	}
}
