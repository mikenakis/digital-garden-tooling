using System.Collections.Generic;
using System.Linq;
using MikeNakis.Kit;
using MikeNakis.Kit.Extensions;
using MikeNakis.Kit.FileSystem;
using Sys = System;
using SysDiag = System.Diagnostics;
using SysGlob = System.Globalization;
using SysIo = System.IO;
using SysRegex = System.Text.RegularExpressions;
using SysText = System.Text;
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
			// The source is in the `obsidian` repository so that Hugo can read the git info of the content; see hugo.yaml.
			+ $" --source \"{digitalGardenDirectoryPath.RelativeDirectory( "obsidian/blog.michael.gr" )}\""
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
		preprocessSvgFiles( digitalGardenDirectoryPath.RelativeDirectory( "obsidian/blog.michael.gr/content" ), preprocessedDirectoryPath.Directory( "content" ) );
		preprocessSvgFiles( customizationsDirectoryPath.Directory( "assets" ), preprocessedDirectoryPath.Directory( "assets" ) );
		preprocessSvgFiles( customizationsDirectoryPath.Directory( "static" ), preprocessedDirectoryPath.Directory( "static" ) );
	}

	// [Claude] On Windows, Inkscape is run from its default install location, which is not necessarily on the PATH.
	// [Claude] On Linux, Inkscape is found through the PATH.
	static readonly string inkscapeCommand = Sys.OperatingSystem.IsWindows()
		? DirectoryPath.FromAbsolutePath( Sys.Environment.GetFolderPath( Sys.Environment.SpecialFolder.ProgramFiles ) ).RelativeFile( @"Inkscape\bin\inkscape.com" ).Path
		: "inkscape";

	// Pre-processes the source tree's SVGs into a target tree with the same layout, stripping editor metadata and converting
	// text to paths. A target file is up to date when its timestamp equals that of its source file, so we never have to read
	// unchanged source files.
	static void preprocessSvgFiles( DirectoryPath sourceDirectoryPath, DirectoryPath targetDirectoryPath )
	{
		Sys.Console.WriteLine( $"INFO: Pre-processing SVG files from '{sourceDirectoryPath}'..." );
		targetDirectoryPath.CreateIfNotExist();
		HashSet<string> relativePaths = new( Sys.StringComparer.OrdinalIgnoreCase );
		List<(FilePath Source, FilePath Target)> newFiles = new();
		List<(FilePath Source, FilePath Target)> conversions = new();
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
				conversions.Add( (sourceFilePath, targetFilePath) );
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
			throw new ApplicationException( $"Found {fontErrors.Count} SVG font errors; the only allowed fonts are {string.Join( ", ", allowedFontFamilies )}, without font-variation-settings or font-stretch" );
		}

		// Inkscape takes a second or two to start, so we convert as many files per invocation as fit in a command line, which
		// is at most 32767 characters including the terminating null. (See the documentation of CreateProcessW.)
		const int maximumCommandLineLength = 32767 - 1;
		// .NET builds the command line from the quoted file name, a space, and the arguments.
		int commandLinePrefixLength = inkscapeCommand.Length + 3;
		for( int index = 0; index < conversions.Count; )
		{
			int firstIndex = index;
			SysText.StringBuilder arguments = new( "--actions=\"" );
			for( ; index < conversions.Count; index++ )
			{
				int previousLength = arguments.Length;
				(FilePath sourceFilePath, FilePath targetFilePath) = conversions[index];
				arguments.Append( SysGlob.CultureInfo.InvariantCulture, $"file-open:{inkscapePathName( sourceFilePath )};export-text-to-path;export-plain-svg;export-filename:{inkscapePathName( targetFilePath )};export-do;file-close;" );
				if( commandLinePrefixLength + arguments.Length + 1 > maximumCommandLineLength ) // +1 for the closing quote
				{
					arguments.Length = previousLength;
					break;
				}
			}
			if( index == firstIndex )
				throw new ApplicationException( $"The command line for converting '{conversions[index].Source}' is too long" );
			arguments.Append( '"' );
			exec( targetDirectoryPath, inkscapeCommand, arguments.ToString() );
		}

		// Inkscape's plain SVG export still contains some editor metadata, so we strip all new files, including converted ones.
		// The timestamp marks a file as up to date, so it is set last.
		foreach( (FilePath sourceFilePath, FilePath targetFilePath) in newFiles )
		{
			if( !targetFilePath.Exists() )
				throw new ApplicationException( $"Inkscape failed to convert '{sourceFilePath}'" );
			string text = targetFilePath.ReadAllText();
			string strippedText = stripSvgEditorMetadata( text );
			if( strippedText != text )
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

		static string inkscapePathName( FilePath filePath ) => filePath.Path.Replace( '\\', '/' );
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
		// Refuse to publish uncommitted changes, because posts get their "last updated" timestamps from git, so uncommitted
		// changes would be published with wrong timestamps.
		DirectoryPath obsidianDirectoryPath = digitalGardenDirectoryPath.Directory( "obsidian" );
		if( !isWorkingCopyClean( obsidianDirectoryPath ) )
			return;

		DirectoryPath destinationDirectoryPath = hugoPublishDirectoryPath;
		StampLastUpdateTimes( obsidianDirectoryPath, destinationDirectoryPath );
		buildRelease( digitalGardenDirectoryPath, destinationDirectoryPath );
		commitAndPush( destinationDirectoryPath );

		Sys.Console.Write( "Press any key to terminate: " );
		Sys.Console.Read();
		return;

		static bool isWorkingCopyClean( DirectoryPath obsidianDirectoryPath )
		{
			string status = execAndCapture( obsidianDirectoryPath, "git", "status --porcelain" );
			if( status.Length == 0 )
				return true;
			Sys.Console.WriteLine( $"ERROR: The working copy in '{obsidianDirectoryPath}' is not clean; commit first. Uncommitted changes:" );
			Sys.Console.Write( status );
			Sys.Console.Write( "Press any key to terminate: " );
			Sys.Console.Read();
			return false;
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

	const string contentRelativePath = "blog.michael.gr/content";
	const string timeCreatedName = "time_created";
	const string timeUpdatedName = "time_updated";
	const string stampCommitMessage = "Stamp time_created and time_updated of the blog posts and pages";

	// [Claude] Writes into the front matter of the posts and pages (the `index.md` files under the content directory) the
	// [Claude] times that Hugo shows (see hugo.yaml), taken from git, and commits the result:
	// [Claude] - Each post or page without `time_created` gets the time of the first commit of its file.
	// [Claude] - Each post or page that changed since the last publish gets in `time_updated` the time of the latest commit
	// [Claude]   that touched its file, unless its `time_updated` differs from what it was at the last publish, because its
	// [Claude]   `time_updated` was then set by hand.
	// [Claude] The last commit of the publish repository was made by the last publish, so the state of the posts and
	// [Claude] pages at the last publish is the last commit of the obsidian repository made before that time.
	public static void StampLastUpdateTimes( DirectoryPath obsidianDirectoryPath, DirectoryPath publishDirectoryPath )
	{
		int stampCount = stampMissingCreationTimes( obsidianDirectoryPath ) + stampChangedUpdateTimes( obsidianDirectoryPath, publishDirectoryPath );
		Sys.Console.WriteLine( $"INFO: Stamped {stampCount} times." );
		if( stampCount > 0 )
			exec( obsidianDirectoryPath, "git", $"commit --quiet --all --message=\"{stampCommitMessage}\"" );
	}

	static int stampMissingCreationTimes( DirectoryPath obsidianDirectoryPath )
	{
		Sys.Console.WriteLine( $"INFO: Stamping '{timeCreatedName}' of the posts and pages that lack it..." );
		int stampCount = 0;
		foreach( FilePath filePath in obsidianDirectoryPath.RelativeDirectory( contentRelativePath ).EnumerateFiles( "index.md", recursive: true ).Collect() )
		{
			string text = filePath.ReadAllText();
			if( !tryGetFrontMatterValue( text, timeCreatedName, out string? currentValue ) || currentValue != null )
				continue;
			string path = obsidianDirectoryPath.GetRelativePathToChild( filePath ).Replace( '\\', '/' );
			// [Claude] Take the last line, because `git log` lists the newest commit first, and with `--follow` an addition
			// [Claude] is listed for each name that the file had.
			string[] addTimes = execAndCapture( obsidianDirectoryPath, "git", $"log --follow --diff-filter=A --format=%aI HEAD -- \"{path}\"" ).Split( '\n', Sys.StringSplitOptions.RemoveEmptyEntries | Sys.StringSplitOptions.TrimEntries );
			if( addTimes.Length == 0 )
				continue;
			filePath.WriteAllText( setFrontMatterValue( text, timeCreatedName, addTimes[^1], afterName: "title" ) );
			Sys.Console.WriteLine( $"INFO: '{path}': {timeCreatedName} (none) -> {addTimes[^1]}" );
			stampCount++;
		}
		return stampCount;
	}

	static int stampChangedUpdateTimes( DirectoryPath obsidianDirectoryPath, DirectoryPath publishDirectoryPath )
	{
		string lastPublishTime = execAndCapture( publishDirectoryPath, "git", "log -1 --format=%cI" ).Trim();
		string baseCommit = execAndCapture( obsidianDirectoryPath, "git", $"rev-list -1 --before={lastPublishTime} HEAD" ).Trim();
		if( baseCommit.Length == 0 )
			throw new ApplicationException( $"The obsidian repository has no commit before the last publish ({lastPublishTime})" );
		Sys.Console.WriteLine( $"INFO: Stamping '{timeUpdatedName}' of the posts and pages changed since the last publish ({lastPublishTime}, commit {baseCommit})..." );

		// [Claude] Read the changes with `-z`, because without it git quotes paths that contain non-ASCII characters.
		// [Claude] With `-z`, each entry is a status followed by one path, or by two paths (old and new) for a rename or a copy.
		string diff = execAndCapture( obsidianDirectoryPath, "git", $"diff --name-status -M -z {baseCommit} HEAD -- {contentRelativePath}" );
		string[] fields = diff.Split( '\0', Sys.StringSplitOptions.RemoveEmptyEntries );
		int stampCount = 0;
		for( int index = 0; index < fields.Length; )
		{
			string status = fields[index++];
			string? oldPath = status[0] is 'R' or 'C' ? fields[index++] : null;
			string path = fields[index++];
			oldPath ??= status[0] == 'A' ? null : path;
			// [Claude] Skip a post or page that was moved without changes, which git reports with similarity 100 ("R100").
			if( status[0] == 'D' || status == "R100" || SysIo.Path.GetFileName( path ) != "index.md" )
				continue;
			FilePath filePath = obsidianDirectoryPath.RelativeFile( path );
			string text = filePath.ReadAllText();
			if( !tryGetFrontMatterValue( text, timeUpdatedName, out string? currentValue ) )
				continue;
			string? baseValue = null;
			if( oldPath != null )
				tryGetFrontMatterValue( execAndCapture( obsidianDirectoryPath, "git", $"show \"{baseCommit}:{oldPath}\"" ), timeUpdatedName, out baseValue );
			if( currentValue != baseValue )
				continue;
			// [Claude] Skip the commits made by this method, because a publish that failed after stamping leaves its commit
			// [Claude] after the last publish, and the times it wrote are not edits.
			string commitTime = execAndCapture( obsidianDirectoryPath, "git", $"log -1 --format=%aI --invert-grep --fixed-strings \"--grep={stampCommitMessage}\" HEAD -- \"{path}\"" ).Trim();
			if( commitTime.Length == 0 || commitTime == currentValue )
				continue;
			filePath.WriteAllText( setFrontMatterValue( text, timeUpdatedName, commitTime, afterName: timeCreatedName ) );
			Sys.Console.WriteLine( $"INFO: '{path}': {timeUpdatedName} {currentValue ?? "(none)"} -> {commitTime}" );
			stampCount++;
		}
		return stampCount;
	}

	static readonly SysRegex.Regex frontMatterRegex = new( @"\A---\r?\n(.*?\r?\n)?---\r?$", SysRegex.RegexOptions.Compiled | SysRegex.RegexOptions.Singleline | SysRegex.RegexOptions.Multiline );

	static SysRegex.Regex frontMatterEntryRegex( string name ) => new( $@"^{SysRegex.Regex.Escape( name )}:[ \t]*(.*?)[ \t]*\r?$", SysRegex.RegexOptions.Multiline );

	// [Claude] Returns false if the text has no front matter; otherwise, returns true, with the value of the entry, or with
	// [Claude] null if the front matter has no such entry.
	static bool tryGetFrontMatterValue( string text, string name, out string? value )
	{
		value = null;
		SysRegex.Match frontMatterMatch = frontMatterRegex.Match( text );
		if( !frontMatterMatch.Success )
			return false;
		SysRegex.Match entryMatch = frontMatterEntryRegex( name ).Match( frontMatterMatch.Groups[1].Value );
		if( entryMatch.Success )
			value = entryMatch.Groups[1].Value;
		return true;
	}

	// [Claude] Returns the text with the front matter entry set to the value.
	// [Claude] A missing entry is added after the entry named `afterName`, or at the end of the front matter if there is
	// [Claude] no such entry, with the line ending of the front matter.
	static string setFrontMatterValue( string text, string name, string value, string afterName )
	{
		SysRegex.Match frontMatterMatch = frontMatterRegex.Match( text );
		SysRegex.Group body = frontMatterMatch.Groups[1];
		string newLine = frontMatterMatch.Value.Contains( "\r\n", Sys.StringComparison.Ordinal ) ? "\r\n" : "\n";
		string newBody;
		SysRegex.Match entryMatch = frontMatterEntryRegex( name ).Match( body.Value );
		if( entryMatch.Success )
			newBody = body.Value[..entryMatch.Groups[1].Index] + value + body.Value[(entryMatch.Groups[1].Index + entryMatch.Groups[1].Length)..];
		else
		{
			SysRegex.Match afterMatch = frontMatterEntryRegex( afterName ).Match( body.Value );
			int insertIndex = afterMatch.Success ? body.Value.IndexOf( '\n', afterMatch.Index ) + 1 : body.Value.Length;
			newBody = body.Value[..insertIndex] + $"{name}: {value}{newLine}" + body.Value[insertIndex..];
		}
		int bodyIndex = body.Success ? body.Index : frontMatterMatch.Value.IndexOf( '\n' ) + 1;
		return text[..bodyIndex] + newBody + text[(bodyIndex + body.Length)..];
	}

	static void buildRelease( DirectoryPath digitalGardenDirectoryPath, DirectoryPath destinationDirectoryPath )
	{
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

	// [Claude] The allowed fonts are the ones installed by the "Setting up Windows" post
	// [Claude] (`2022/2022-12-setting-up-windows`).
	// Inkscape (text-to-path) and Chromium (Obsidian, `hugo server`) resolve any other font, including generic names like
	// `sans-serif`, each in their own way, so the published SVG would differ from what was seen while editing.
	// [Claude] The fonts are installed as static files, so each width of Noto Sans is a family of its own.
	// Chromium ignores `font-stretch` for such families, so narrower text must name its width family.
	static readonly string[] allowedFontFamilies = { "Anton", "Bitter", "Noto Sans", "Noto Sans SemiCondensed", "Noto Sans Condensed", "Noto Sans ExtraCondensed", "Noto Sans Mono", "EB Garamond" };
	static readonly HashSet<SysXmlLinq.XName> textElementNames = new[] { "text", "tspan", "textPath", "flowRoot", "flowPara", "flowSpan", "flowDiv" }.Select( name => svgNamespace + name ).ToHashSet();

	// [Claude] Return an error message for each piece of text in the SVG whose font is not one of the allowed fonts, or
	// whose font is varied by `font-variation-settings` or `font-stretch`.
	// The font of a piece of text is the first family listed in its effective `font-family`.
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
			string? fontFamily = getEffectiveProperty( element, "font-family" );
			if( fontFamily == null )
				yield return $"'{filePath}': text '{text}' has no font-family";
			else if( !allowedFontFamilies.Contains( fontFamily.Split( ',' )[0].Trim().Trim( '\'', '"' ) ) )
				yield return $"'{filePath}': text '{text}' uses font-family {fontFamily}";
			string? fontVariationSettings = getEffectiveProperty( element, "font-variation-settings" );
			if( fontVariationSettings is not null and not "normal" )
				yield return $"'{filePath}': text '{text}' uses font-variation-settings {fontVariationSettings}";
			string? fontStretch = getEffectiveProperty( element, "font-stretch" );
			if( fontStretch is not null and not "normal" and not "100%" )
				yield return $"'{filePath}': text '{text}' uses font-stretch {fontStretch}";
		}
	}

	// [Claude] Return the value of the property in effect for the element, from the element itself or the nearest
	// [Claude] ancestor that sets it.
	// On each element the `style` attribute is checked before the presentation attribute of the same name, because CSS
	// overrides SVG presentation attributes.
	static string? getEffectiveProperty( SysXmlLinq.XElement element, string propertyName )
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

	static string execAndCapture( DirectoryPath workingDirectoryPath, string command, string arguments )
	{
		SysDiag.ProcessStartInfo startInfo = new SysDiag.ProcessStartInfo( command, arguments );
		startInfo.WorkingDirectory = workingDirectoryPath.Path;
		startInfo.RedirectStandardOutput = true;
		// [Claude] Decode the output as UTF-8, which is what git writes, because the default on Windows is the console
		// [Claude] code page, which would garble non-ASCII paths and text.
		startInfo.StandardOutputEncoding = SysText.Encoding.UTF8;
		using( SysDiag.Process process = new SysDiag.Process() )
		{
			process.StartInfo = startInfo;
			if( !process.Start() )
				throw new SysIo.IOException();
			string output = process.StandardOutput.ReadToEnd();
			process.WaitForExit();
			if( process.ExitCode != 0 )
				throw new ApplicationException( $"The command '{command}' returned {process.ExitCode} in directory '{workingDirectoryPath}'" );
			return output;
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
