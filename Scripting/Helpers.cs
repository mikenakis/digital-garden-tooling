using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using MikeNakis.Kit;
using MikeNakis.Kit.Extensions;
using MikeNakis.Kit.FileSystem;
using Sys = System;
using SysDiag = System.Diagnostics;
using SysIo = System.IO;
using SysRegex = System.Text.RegularExpressions;
using SysXmlLinq = System.Xml.Linq;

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

	static string getHugoCommonArguments( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath )
	{
		return ""
			// + " --panicOnWarning" // panic on first WARNING log PEARL: hugo does not offer the ability to print messages, so if we want to print anything it has to be a warning, so we cannot panic on them.
			// + " --printPathWarnings" // print warnings on duplicate target paths etc. PEARL: cannot use because these warnings keep randomly popping up.
			// + " --printUnusedTemplates" // print warnings on unused templates. PEARL: cannot use because the stack theme issues such a warning.
			+ " --printI18nWarnings" // print missing translations
			+ " --gc" // enable to run some cleanup tasks (remove unused cache files) after the build
			+ " --cleanDestinationDir" // remove files from destination not found in static directories
			+ " --logLevel info" // log level (debug|info|warn|error)
			+ $" --themesDir \"{digitalGardenDirectoryPath.Directory( "hugo-themes" )}\""
			// The source is in the `obsidian` repository so that Hugo can read the git info of the content; see hugo.yaml.
			+ $" --source \"{digitalGardenDirectoryPath.RelativeDirectory( "obsidian/blog.michael.gr" )}\""
			+ $" --config \"{digitalGardenDirectoryPath.Directory( "blog.michael.gr-hugo-theme-customizations" ).File( "hugo.yaml" )}\""
			// PEARL: these directories are relative to the configuration file, even when specified from the
			// command-line and the current directory is elsewhere.
			+ $" --destination \"{destinationDirectoryPath}\"";
	}

	public static void Do_michael_gr_hugo_debug( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath destinationDirectoryPath = digitalGardenDirectoryPath.Directory( "michael.gr-hugo-debug" );

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "server"
			+ " --disableFastRender"
			+ " --navigateToChanged"
			+ " --buildDrafts" // include content marked as draft
			+ " --buildExpired" // include expired content
			+ " --buildFuture" // include content with publish date in the future
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath ) );
	}

	public static void Do_michael_gr_hugo_publish( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath destinationDirectoryPath = digitalGardenDirectoryPath.Directory( "michael.gr-hugo-publish" );

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "build"
			+ " --minify" // minify any supported output format (HTML, XML etc.)
			+ " --ignoreCache" // ignores the cache directory
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath ) );

		Sys.Console.WriteLine( "Stripping editor metadata from SVG files..." );
		stripSvgEditorMetadata( destinationDirectoryPath );

		Sys.Console.WriteLine( "Staging..." );
		exec( destinationDirectoryPath, "git", "add ." );
		Sys.Console.WriteLine( $"Committing... (Working directory: {destinationDirectoryPath})" );
		int exitCode = tryExec( destinationDirectoryPath, "git", "commit --quiet --message=\"single-click-commit\"" );
		if( exitCode != 0 )
		{
			Sys.Console.WriteLine( $"Exit code {exitCode}" );
		}
		else
		{
			Sys.Console.WriteLine( $"Pushing... (Working directory: {destinationDirectoryPath})" );
			exec( destinationDirectoryPath, "git", "push --quiet" );
		}

		Sys.Console.Write( "Press any key to terminate: " );
		Sys.Console.Read();
	}

	static readonly SysXmlLinq.XNamespace svgNamespace = "http://www.w3.org/2000/svg";
	static readonly SysXmlLinq.XNamespace[] editorNamespaces =
	{
		"http://www.inkscape.org/namespaces/inkscape",
		"http://sodipodi.sourceforge.net/DTD/sodipodi-0.dtd"
	};
	static readonly SysRegex.Regex inkscapeCssPropertyRegex = new( @"-inkscape-[a-z-]+:[^;]*;?", SysRegex.RegexOptions.Compiled );

	static void stripSvgEditorMetadata( DirectoryPath directoryPath )
	{
		int count = 0;
		foreach( FilePath filePath in directoryPath.EnumerateFiles( "*.svg", recursive: true ) )
		{
			SysXmlLinq.XDocument document = SysXmlLinq.XDocument.Parse( filePath.ReadAllText(), SysXmlLinq.LoadOptions.PreserveWhitespace );
			SysXmlLinq.XElement root = document.Root.OrThrow();
			bool changed = false;
			foreach( SysXmlLinq.XElement element in root.DescendantsAndSelf().Where( e => e.Name == svgNamespace + "metadata" || editorNamespaces.Contains( e.Name.Namespace ) ).Collect() )
			{
				element.Remove();
				changed = true;
			}
			foreach( SysXmlLinq.XAttribute attribute in root.DescendantsAndSelf().Attributes().Where( a => !a.IsNamespaceDeclaration && editorNamespaces.Contains( a.Name.Namespace ) ).Collect() )
			{
				attribute.Remove();
				changed = true;
			}
			foreach( SysXmlLinq.XAttribute attribute in root.DescendantsAndSelf().Attributes( "style" ) )
			{
				string style = inkscapeCssPropertyRegex.Replace( attribute.Value, "" );
				if( style == attribute.Value )
					continue;
				attribute.Value = style;
				changed = true;
			}
			HashSet<string> usedNamespaces = root.DescendantsAndSelf().Select( e => e.Name.NamespaceName ) //
				.Concat( root.DescendantsAndSelf().Attributes().Where( a => !a.IsNamespaceDeclaration ).Select( a => a.Name.NamespaceName ) ) //
				.ToHashSet();
			foreach( SysXmlLinq.XAttribute attribute in root.DescendantsAndSelf().Attributes().Where( a => a.Name.Namespace == SysXmlLinq.XNamespace.Xmlns && !usedNamespaces.Contains( a.Value ) ).Collect() )
			{
				attribute.Remove();
				changed = true;
			}
			if( !changed )
				continue;
			string declaration = document.Declaration == null ? "" : document.Declaration + "\n";
			filePath.WriteAllText( declaration + document.ToString( SysXmlLinq.SaveOptions.DisableFormatting ) );
			count++;
		}
		Sys.Console.WriteLine( $"INFO: Stripped {count} SVG files." );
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
