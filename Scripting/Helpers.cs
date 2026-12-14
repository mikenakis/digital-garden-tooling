using System.Collections.Generic;
using System.Linq;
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

	static string getHugoCommonArguments( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath, params string[] configFileNames )
	{
		DirectoryPath customizationsDirectoryPath = digitalGardenDirectoryPath.Directory( "blog.michael.gr-hugo-theme-customizations" );
		return ""
			// + " --panicOnWarning" // panic on first WARNING log PEARL: hugo does not offer the ability to print messages, so if we want to print anything it has to be a warning, so we cannot panic on them.
			// + " --printPathWarnings" // print warnings on duplicate target paths etc. PEARL: cannot use because these warnings keep randomly popping up.
			// + " --printUnusedTemplates" // print warnings on unused templates. PEARL: cannot use because the stack theme issues such a warning.
			+ " --printI18nWarnings" // print missing translations
			+ " --gc" // enable to run some cleanup tasks (remove unused cache files) after the build
			+ " --cleanDestinationDir" // remove files from destination not found in static directories
			+ " --logLevel info" // log level (debug|info|warn|error)
			+ $" --themesDir \"{digitalGardenDirectoryPath.Directory( "hugo-themes" )}\""
			// The source is in the `digital-garden-obsidian-vault` repository so that Hugo can read the git info of the content; see hugo.yaml.
			+ $" --source \"{digitalGardenDirectoryPath.RelativeDirectory( "digital-garden-obsidian-vault/blog.michael.gr" )}\""
			+ $" --config \"{configFileNames.Select( fileName => customizationsDirectoryPath.File( fileName ).Path ).MakeString( "," )}\""
			// PEARL: these directories are relative to the configuration file, even when specified from the
			// command-line and the current directory is elsewhere.
			+ $" --destination \"{destinationDirectoryPath}\"";
	}

	// Pre-processes all of the blog's SVGs (in content, assets and static) into `temp/preprocessed-svg`, from where the
	// publish build takes them instead of from their source directories; see hugo-publish.yaml.
	static void preprocessSvgFiles( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath customizationsDirectoryPath = digitalGardenDirectoryPath.Directory( "blog.michael.gr-hugo-theme-customizations" );
		DirectoryPath preprocessedDirectoryPath = digitalGardenDirectoryPath.RelativeDirectory( "temp/preprocessed-svg" );
		preprocessSvgFiles( digitalGardenDirectoryPath.RelativeDirectory( "digital-garden-obsidian-vault/blog.michael.gr/content" ), preprocessedDirectoryPath.Directory( "content" ) );
		preprocessSvgFiles( customizationsDirectoryPath.Directory( "assets" ), preprocessedDirectoryPath.Directory( "assets" ) );
		preprocessSvgFiles( customizationsDirectoryPath.Directory( "static" ), preprocessedDirectoryPath.Directory( "static" ) );
	}

	// Pre-processes the source tree's SVGs into a target tree with the same layout, stripping editor metadata and converting
	// text to paths. A target file is up to date when its timestamp equals that of its source file, so we never have to read
	// unchanged source files.
	static void preprocessSvgFiles( DirectoryPath sourceDirectoryPath, DirectoryPath targetDirectoryPath )
	{
		Sys.Console.WriteLine( $"INFO: Pre-processing SVG files from '{sourceDirectoryPath}'..." );
		targetDirectoryPath.CreateIfNotExist();
		HashSet<string> relativePaths = new( Sys.StringComparer.OrdinalIgnoreCase );
		List<(FilePath Source, FilePath Target)> newFiles = new();
		List<(FilePath Source, FilePath Target, string Text)> conversions = new();
		List<string> fontErrors = new();
		foreach( FilePath sourceFilePath in sourceDirectoryPath.EnumerateFiles( "*.svg", recursive: true ) )
		{
			string relativePath = sourceDirectoryPath.GetRelativePathToChild( sourceFilePath );
			relativePaths.Add( relativePath );
			FilePath targetFilePath = targetDirectoryPath.RelativeFile( relativePath );
			if( targetFilePath.Exists() && targetFilePath.LastWriteTimeUtc == sourceFilePath.LastWriteTimeUtc )
				continue;
			targetFilePath.Directory.CreateIfNotExist();
			// Deleted first, so that a failed conversion leaves no stale file behind which would look up to date.
			targetFilePath.DeleteIfExists();
			newFiles.Add( (sourceFilePath, targetFilePath) );
			string text = sourceFilePath.ReadAllText();
			if( text.Contains( "<text", Sys.StringComparison.Ordinal ) || text.Contains( "<flowRoot", Sys.StringComparison.Ordinal ) )
			{
				fontErrors.AddRange( findFontErrors( sourceFilePath, text ) );
				conversions.Add( (sourceFilePath, targetFilePath, text) );
			}
			else
				sourceFilePath.CopyTo( targetFilePath, overwrite: false );
		}

		// [Claude] Refuse to convert while any text has a font error.
		// The target files of changed sources have already been deleted, so the same sources are checked again on the next run.
		if( fontErrors.Count > 0 )
		{
			foreach( string fontError in fontErrors )
				Sys.Console.WriteLine( $"ERROR: {fontError}" );
			throw new ApplicationException( $"Found {fontErrors.Count} SVG font errors; the only allowed fonts are {string.Join( ", ", SvgTextToPaths.FontFamilies )}, without font-variation-settings or font-stretch" );
		}

		// [Claude] Convert the text of all files before writing any of them, so that a file with an error is checked again
		// [Claude] on the next run, the same way as a file with a font error.
		Dictionary<string, string> convertedTexts = new();
		List<string> conversionErrors = new();
		foreach( (FilePath sourceFilePath, FilePath targetFilePath, string text) in conversions )
			convertedTexts.Add( targetFilePath.Path, SvgTextToPaths.Convert( sourceFilePath, text, conversionErrors ) );
		if( conversionErrors.Count > 0 )
		{
			foreach( string conversionError in conversionErrors )
				Sys.Console.WriteLine( $"ERROR: {conversionError}" );
			throw new ApplicationException( $"Found {conversionErrors.Count} SVG text errors" );
		}

		// [Claude] Strip the editor metadata from all new files, including the converted ones.
		// The timestamp marks a file as up to date, so it is set last.
		foreach( (FilePath sourceFilePath, FilePath targetFilePath) in newFiles )
		{
			bool converted = convertedTexts.TryGetValue( targetFilePath.Path, out string? convertedText );
			string text = convertedText ?? targetFilePath.ReadAllText();
			string strippedText = stripSvgEditorMetadata( text );
			if( converted || strippedText != text )
				targetFilePath.WriteAllText( strippedText );
			targetFilePath.SetLastWriteTimeUtc( sourceFilePath.LastWriteTimeUtc );
		}

		int deleteCount = 0;
		foreach( FilePath targetFilePath in targetDirectoryPath.EnumerateFiles( "*", recursive: true ).Collect() )
		{
			if( relativePaths.Contains( targetDirectoryPath.GetRelativePathToChild( targetFilePath ) ) )
				continue;
			targetFilePath.Delete();
			deleteCount++;
		}
		Sys.Console.WriteLine( $"INFO: Copied {newFiles.Count - conversions.Count}, converted {conversions.Count}, deleted {deleteCount} SVG files." );
	}

	// [Claude] The output of Hugo goes to Temp, because it can be regenerated, and the publish directory can be cloned
	// [Claude] again from its remote.
	static readonly DirectoryPath hugoOutputDirectoryPath = DotNetHelpers.GetTempDirectoryPath().Directory( "michael.gr-hugo" );
	static readonly DirectoryPath hugoDebugDirectoryPath = hugoOutputDirectoryPath.Directory( "debug" );
	static readonly DirectoryPath hugoPublishDirectoryPath = hugoOutputDirectoryPath.Directory( "publish" );

	public static void Do_michael_gr_hugo_debug( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath destinationDirectoryPath = hugoDebugDirectoryPath;

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "server"
			+ " --disableFastRender"
			+ " --navigateToChanged"
			+ " --buildDrafts" // include content marked as draft
			+ " --buildExpired" // include expired content
			+ " --buildFuture" // include content with publish date in the future
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath, "hugo.yaml" ) );
	}

	// [Claude] Builds the same site as `hugo-debug` once, without serving it, so that a tool (the blog-screenshots
	// [Claude] trinket) can serve it on a port of its own while a `hugo-debug` server keeps running.
	// [Claude] The development environment is requested explicitly, because `hugo build` defaults to production,
	// [Claude] while `hugo server` (which `hugo-debug` runs) defaults to development, and the templates may differ
	// [Claude] between the two.
	// [Claude] The build gets a resource directory (from hugo-snapshot.yaml) and a cache directory of its own,
	// [Claude] because it would otherwise write to the ones that a running `hugo-debug` server uses.
	public static void Do_michael_gr_hugo_snapshot( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath, string baseUrl )
	{
		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "build"
			+ " --environment development"
			+ " --buildDrafts" // include content marked as draft
			+ " --buildExpired" // include expired content
			+ " --buildFuture" // include content with publish date in the future
			+ $" --baseURL \"{baseUrl}\""
			+ $" --cacheDir \"{digitalGardenDirectoryPath.RelativeDirectory( "temp/hugo-snapshot/cache" )}\""
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath, "hugo.yaml", "hugo-snapshot.yaml" ) );
	}

	// [Claude] Build into the publish directory, so that the build produces exactly the files that would be published,
	// [Claude] and so that it does not delete files from under a running `hugo-debug` server, which renders to
	// [Claude] `michael.gr-hugo/debug` in Temp.
	public static void Do_michael_gr_hugo_build( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath destinationDirectoryPath = hugoPublishDirectoryPath;
		buildRelease( digitalGardenDirectoryPath, destinationDirectoryPath );
	}

	public static void Do_michael_gr_hugo_publish( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath destinationDirectoryPath = hugoPublishDirectoryPath;
		buildRelease( digitalGardenDirectoryPath, destinationDirectoryPath );
		commitAndPush( destinationDirectoryPath );

		waitForKey();
		return;

		// [Claude] Skip the wait when the input is redirected, because then nobody is there to press a key (e.g. in the
		// [Claude] GitHub Actions workflow `publish-blog.yml`).
		static void waitForKey()
		{
			if( Sys.Console.IsInputRedirected )
				return;
			Sys.Console.Write( "Press any key to terminate: " );
			Sys.Console.Read();
		}

		static void commitAndPush( DirectoryPath destinationDirectoryPath )
		{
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
		}
	}

	// [Claude] Throws, naming each post or page (each `index.md` file under the content directory) that lacks a line
	// [Claude] setting `time_created` or `time_updated` to a value, because Hugo takes the times that it shows from these
	// [Claude] entries (see hugo.yaml), and nothing but the author of a post or page sets them.
	// [Claude] Drafts are skipped, because the release build leaves them out.
	static void checkTimes( DirectoryPath digitalGardenDirectoryPath )
	{
		DirectoryPath contentDirectoryPath = digitalGardenDirectoryPath.RelativeDirectory( "digital-garden-obsidian-vault/blog.michael.gr/content" );
		Sys.Console.WriteLine( "INFO: Checking that every post and page has time_created and time_updated..." );

		// [Claude] Count in each file the lines that set `time_created` or `time_updated` to a value, so that a file with
		// [Claude] fewer than two such lines lacks one of them.
		// [Claude] Each line of the output is the path of a file, a colon and the count; the count is taken from after the
		// [Claude] last colon, because a path may contain colons.
		List<string> incompletePaths = new();
		foreach( string line in grep( contentDirectoryPath, "--count --extended-regexp \"^(time_created|time_updated):[[:space:]]*[^[:space:]]\"" ) )
		{
			int colonIndex = line.LastIndexOf( ':' );
			if( int.Parse( line[(colonIndex + 1)..], Sys.Globalization.CultureInfo.InvariantCulture ) < 2 )
				incompletePaths.Add( line[..colonIndex] );
		}
		HashSet<string> draftPaths = grep( contentDirectoryPath, "--files-with-matches --extended-regexp \"^draft:[[:space:]]*true\"" ).ToHashSet();
		List<string> errorPaths = incompletePaths.Where( path => !draftPaths.Contains( path ) ).ToList();
		if( errorPaths.Count > 0 )
		{
			foreach( string path in errorPaths )
				Sys.Console.WriteLine( $"ERROR: '{path}' lacks time_created or time_updated" );
			throw new ApplicationException( $"Found {errorPaths.Count} posts or pages without time_created or time_updated" );
		}
	}

	static void buildRelease( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath )
	{
		checkTimes( digitalGardenDirectoryPath );
		preprocessSvgFiles( digitalGardenDirectoryPath );

		Sys.Console.WriteLine( $"INFO: Launching hugo..." );
		exec( digitalGardenDirectoryPath, "hugo", "build"
			+ " --minify" // minify any supported output format (HTML, XML etc.)
			+ " --ignoreCache" // ignores the cache directory
			+ getHugoCommonArguments( digitalGardenDirectoryPath, destinationDirectoryPath, "hugo.yaml", "hugo-publish.yaml" ) );
	}

	static readonly SysXmlLinq.XNamespace svgNamespace = "http://www.w3.org/2000/svg";
	static readonly SysXmlLinq.XNamespace[] editorNamespaces =
	{
		"http://www.inkscape.org/namespaces/inkscape",
		"http://sodipodi.sourceforge.net/DTD/sodipodi-0.dtd"
	};
	static readonly SysRegex.Regex inkscapeCssPropertyRegex = new( @"-inkscape-[a-z-]+:[^;]*;?", SysRegex.RegexOptions.Compiled );

	static readonly HashSet<SysXmlLinq.XName> textElementNames = new[] { "text", "tspan", "textPath", "flowRoot", "flowPara", "flowSpan", "flowDiv" }.Select( name => svgNamespace + name ).ToHashSet();

	// [Claude] Return an error message for each piece of text in the SVG whose font is not one of the families of the
	// [Claude] font files of `SvgTextToPaths`, or whose font is varied by `font-variation-settings` or `font-stretch`.
	// The font of a piece of text is the first family listed in its effective `font-family`.
	// [Claude] Inkscape and Chromium (Obsidian, `hugo server`) resolve any other font, including generic names like
	// `sans-serif`, each in their own way, so the published SVG would differ from what was seen while editing.
	// [Claude] The fonts are installed as static files, so each width of Noto Sans is a family of its own.
	// Chromium ignores `font-stretch` for such families, so narrower text must name its width family.
	// Chromium applies neither `font-variation-settings` nor `font-stretch` to the installed static fonts, while Inkscape
	// and Firefox do, so text that uses either would look different in Obsidian than in the published SVG.
	static IEnumerable<string> findFontErrors( FilePath filePath, string svgText )
	{
		SysXmlLinq.XElement root = SysXmlLinq.XDocument.Parse( svgText ).Root.OrThrow();
		if( root.Descendants( svgNamespace + "style" ).Any( e => e.Value.Contains( "font-", Sys.StringComparison.Ordinal ) ) )
			yield return $"'{filePath}': a <style> element sets font properties, which this check cannot follow";
		foreach( SysXmlLinq.XElement element in root.Descendants().Where( e => textElementNames.Contains( e.Name ) ) )
		{
			string text = string.Concat( element.Nodes().OfType<SysXmlLinq.XText>().Select( t => t.Value ) ).Trim();
			if( text.Length == 0 )
				continue;
			string? fontFamily = GetEffectiveProperty( element, "font-family" );
			if( fontFamily == null )
				yield return $"'{filePath}': text '{text}' has no font-family";
			else if( !SvgTextToPaths.FontFamilies.Contains( fontFamily.Split( ',' )[0].Trim().Trim( '\'', '"' ) ) )
				yield return $"'{filePath}': text '{text}' uses font-family {fontFamily}";
			string? fontVariationSettings = GetEffectiveProperty( element, "font-variation-settings" );
			if( fontVariationSettings is not null and not "normal" )
				yield return $"'{filePath}': text '{text}' uses font-variation-settings {fontVariationSettings}";
			string? fontStretch = GetEffectiveProperty( element, "font-stretch" );
			if( fontStretch is not null and not "normal" and not "100%" )
				yield return $"'{filePath}': text '{text}' uses font-stretch {fontStretch}";
		}
	}

	// [Claude] Return the value of the property in effect for the element, from the element itself or the nearest
	// [Claude] ancestor that sets it.
	// On each element the `style` attribute is checked before the presentation attribute of the same name, because CSS
	// overrides SVG presentation attributes.
	public static string? GetEffectiveProperty( SysXmlLinq.XElement element, string propertyName )
	{
		for( SysXmlLinq.XElement? current = element; current != null; current = current.Parent )
		{
			string? style = current.Attribute( "style" )?.Value;
			if( style != null )
				foreach( string declaration in style.Split( ';' ) )
				{
					string[] parts = declaration.Split( ':', 2 );
					if( parts.Length == 2 && parts[0].Trim() == propertyName )
						return parts[1].Trim();
				}
			string? attribute = current.Attribute( propertyName )?.Value;
			if( attribute != null )
				return attribute.Trim();
		}
		return null;
	}

	static string stripSvgEditorMetadata( string svgText )
	{
		SysXmlLinq.XDocument document = SysXmlLinq.XDocument.Parse( svgText, SysXmlLinq.LoadOptions.PreserveWhitespace );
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
			return svgText;
		string declaration = document.Declaration == null ? "" : document.Declaration + "\n";
		return declaration + document.ToString( SysXmlLinq.SaveOptions.DisableFormatting );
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

	// [Claude] Runs grep on the `index.md` files under the directory and returns the lines of its output, with paths
	// [Claude] relative to the directory.
	// [Claude] grep exits with 1 when it selects no lines, which is a valid result, so only a higher exit code fails.
	static IEnumerable<string> grep( DirectoryPath directoryPath, string arguments )
	{
		SysDiag.ProcessStartInfo startInfo = new SysDiag.ProcessStartInfo( "grep", $"--recursive --include=index.md {arguments} ." );
		startInfo.WorkingDirectory = directoryPath.Path;
		startInfo.RedirectStandardOutput = true;
		// [Claude] Decode the output as UTF-8, because the default on Windows is the console code page, which would garble
		// [Claude] non-ASCII paths.
		startInfo.StandardOutputEncoding = DotNetHelpers.BomlessUtf8;
		using( SysDiag.Process process = new SysDiag.Process() )
		{
			process.StartInfo = startInfo;
			if( !process.Start() )
				throw new SysIo.IOException();
			string output = process.StandardOutput.ReadToEnd();
			process.WaitForExit();
			if( process.ExitCode > 1 )
				throw new ApplicationException( $"The command 'grep' returned {process.ExitCode} in directory '{directoryPath}'" );
			return output.Split( '\n', Sys.StringSplitOptions.RemoveEmptyEntries | Sys.StringSplitOptions.TrimEntries ) //
				.Select( line => line.StartsWith( "./", Sys.StringComparison.Ordinal ) ? line[2..] : line );
		}
	}

	public static void Pause()
	{
		Sys.Console.Write( "Press [Enter] to terminate: " );
		Sys.Console.ReadLine();
	}
}

static class Extensions
{
	/// <summary>
	/// Returns all of the <see cref="SysXmlLinq.XAttribute"/>s for each <see cref="SysXmlLinq.XElement"/> of
	/// this <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XElement"/>.
	/// </summary>
	/// <returns>
	/// An <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XAttribute"/> containing the XML
	/// Attributes for every <see cref="SysXmlLinq.XElement"/> in the target <see cref="IEnumerable{T}"/>
	/// of <see cref="SysXmlLinq.XElement"/>.
	/// </returns>
	public static IEnumerable<SysXmlLinq.XAttribute> Attributes( this IEnumerable<SysXmlLinq.XElement?> source ) => SysXmlLinq.Extensions.Attributes( source );

	/// <summary>
	/// Returns an <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XElement"/> containing the
	/// <see cref="SysXmlLinq.XElement"/> and it's descendants (children and children's children down
	/// to the leaf nodes).  This is done for each <see cref="SysXmlLinq.XElement"/> in this <see cref="IEnumerable{T}"/>
	/// of <see cref="SysXmlLinq.XElement"/>.
	/// </summary>
	/// <returns>
	/// An <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XElement"/> containing the
	/// <see cref="SysXmlLinq.XElement"/> and it's descendants (children and children's children down
	/// to the leaf nodes).  This is done for each <see cref="SysXmlLinq.XElement"/> in this <see cref="IEnumerable{T}"/>
	/// of <see cref="SysXmlLinq.XElement"/>.
	/// </returns>
	public static IEnumerable<SysXmlLinq.XElement> DescendantsAndSelf( this IEnumerable<SysXmlLinq.XElement?> source ) => SysXmlLinq.Extensions.DescendantsAndSelf( source );

	/// <summary>
	/// Returns the <see cref="SysXmlLinq.XAttribute"/>s that have a matching <see cref="SysXmlLinq.XName"/>.  Each
	/// <see cref="SysXmlLinq.XElement"/>'s <see cref="SysXmlLinq.XAttribute"/>s in the target <see cref="IEnumerable{TemporaryFile}"/>
	/// of <see cref="SysXmlLinq.XElement"/> are scanned for a matching <see cref="SysXmlLinq.XName"/>.
	/// </summary>
	/// <returns>
	/// An <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XAttribute"/> containing the XML
	/// Attributes with a matching <see cref="SysXmlLinq.XName"/> for every <see cref="SysXmlLinq.XElement"/> in
	/// the target <see cref="IEnumerable{T}"/> of <see cref="SysXmlLinq.XElement"/>.
	/// </returns>
	public static IEnumerable<SysXmlLinq.XAttribute> Attributes( this IEnumerable<SysXmlLinq.XElement?> source, SysXmlLinq.XName? name ) => SysXmlLinq.Extensions.Attributes( source, name );
}
