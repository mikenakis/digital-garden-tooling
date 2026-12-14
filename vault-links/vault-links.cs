// [Claude] Checks the links of an Obsidian vault, and moves or renames notes and folders in the vault while keeping
// every link to them, and every link inside them, pointing at the same target.
// [Claude] A move done outside Obsidian (from the shell, git or file tools) does not update any link, and a move done
// inside Obsidian knows nothing about the `aliases` of a Hugo site, so this tool does both: it rewrites the links, and
// when the folder name of a Hugo page bundle changes, it adds the old address to the `aliases` of the bundle, so that
// the old address keeps working.
// [Claude] See README.md for the commands and the settings.

#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

Console.OutputEncoding = new UTF8Encoding( false );
string vaultRoot = Directory.GetCurrentDirectory();
try
{
	if( args.Length >= 2 && args[0] == "--vault" )
	{
		vaultRoot = Path.GetFullPath( args[1] );
		args = args[2..];
	}
	bool dryRun = args.Length > 0 && args[^1] == "--dry-run";
	if( dryRun )
		args = args[..^1];
	if( args.Length == 1 && args[0] == "check" && !dryRun )
		return Commands.Check( vaultRoot );
	if( args.Length == 2 && args[0] == "links" && !dryRun )
		return Commands.Links( vaultRoot, args[1] );
	if( args.Length >= 3 && args.Length % 2 == 1 && args[0] == "move" )
		return Commands.Move( vaultRoot, args[1..].Chunk( 2 ).Select( pair => (pair[0], pair[1]) ).ToList(), dryRun );
	if( args.Length == 1 && args[0] == "garden-folders" )
		return GardenFolders.Run( vaultRoot, dryRun );
	throw new ApplicationException( "Usage: vault-links [--vault <path>] check | links <note> | " +
		"move <old path> <new path> [<old path> <new path> ...] [--dry-run] | garden-folders [--dry-run]" );
}
catch( ApplicationException exception )
{
	Console.Error.WriteLine( exception.Message );
	return 1;
}

static class Commands
{
	public static int Check( string vaultRoot )
	{
		Vault vault = Vault.Load( vaultRoot );
		List<Link> brokenLinks = vault.Links.Where( link => !link.IsResolved ).ToList();
		foreach( Link link in brokenLinks )
			Console.WriteLine( $"{Path.GetRelativePath( vaultRoot, link.SourceFile )}({link.LineNumber}): {link.Target}" );
		Console.WriteLine( $"{vault.Links.Count} links in {vault.Files.Count} notes; {brokenLinks.Count} broken." );
		return 0;
	}

	public static int Links( string vaultRoot, string noteArgument )
	{
		string note = Path.GetFullPath( noteArgument, vaultRoot );
		Vault vault = Vault.Load( vaultRoot );
		foreach( Link link in vault.Links.Where( link => string.Equals( link.SourceFile, note, StringComparison.OrdinalIgnoreCase ) ) )
			Console.WriteLine( $"({link.LineNumber}) {link.Kind} '{link.Target}' -> {(link.ResolvedPath == null ? "BROKEN" : Path.GetRelativePath( vaultRoot, link.ResolvedPath ))}" );
		return 0;
	}

	public static int Move( string vaultRoot, List<(string Old, string New)> arguments, bool dryRun )
	{
		List<(string OldPath, string NewPath)> moves = new();
		foreach( (string oldArgument, string newArgument) in arguments )
		{
			string oldPath = Path.TrimEndingDirectorySeparator( Path.GetFullPath( oldArgument, vaultRoot ) );
			string newPath = Path.TrimEndingDirectorySeparator( Path.GetFullPath( newArgument, vaultRoot ) );
			if( Directory.Exists( oldPath ) && Paths.IsWithin( newPath, oldPath ) )
				throw new ApplicationException( $"Cannot move a folder into itself: {oldArgument}" );
			foreach( (string otherOldPath, _) in moves )
				if( string.Equals( oldPath, otherOldPath, StringComparison.OrdinalIgnoreCase ) || Paths.IsWithin( oldPath, otherOldPath ) || Paths.IsWithin( otherOldPath, oldPath ) )
					throw new ApplicationException( $"Overlapping moves: move each file or folder only once: {oldArgument}" );
			moves.Add( (oldPath, newPath) );
		}
		MoveAll( vaultRoot, moves, dryRun );
		if( !dryRun )
			foreach( (string oldPath, _) in moves )
				OutsideMentions.Report( vaultRoot, oldPath );
		return 0;
	}

	/// <summary>[Claude] Moves files and folders all at once: the vault is read once, every link to and in the moved
	/// entries is rewritten, everything is moved, and the vault is read once more to verify every link.
	/// When anything fails, every move and every rewrite is undone.</summary>
	public static void MoveAll( string vaultRoot, List<(string OldPath, string NewPath)> moves, bool dryRun )
	{
		FileIndex index = new( vaultRoot );
		foreach( (string oldPath, string newPath) in moves )
		{
			if( !Paths.IsWithin( oldPath, vaultRoot ) || !Paths.IsWithin( newPath, vaultRoot ) )
				throw new ApplicationException( "Both paths must be inside the vault." );
			if( !Directory.Exists( oldPath ) && !File.Exists( oldPath ) )
				throw new ApplicationException( $"Not found: {oldPath}" );
			if( index.Find( newPath ) != null && !string.Equals( oldPath, newPath, StringComparison.OrdinalIgnoreCase ) )
				throw new ApplicationException( $"Already exists: {newPath}" );
		}
		Relocation relocation = new( moves );

		Vault before = Vault.Load( vaultRoot );
		Dictionary<string, string> newContents = Rewriter.Rewrite( before, relocation );
		List<string> aliasNotes = Aliases.Add( before, relocation, newContents );
		foreach( string file in newContents.Keys.Order() )
			Console.WriteLine( $"rewrite {Path.GetRelativePath( vaultRoot, file )}{(aliasNotes.Contains( file ) ? " (alias added)" : "")}" );
		foreach( (string oldPath, string newPath) in moves )
			Console.WriteLine( $"move {Path.GetRelativePath( vaultRoot, oldPath )} -> {Path.GetRelativePath( vaultRoot, newPath )}" );
		if( dryRun )
		{
			Console.WriteLine( "Dry run: nothing changed." );
			return;
		}

		Dictionary<string, (byte[] Bytes, DateTime Time)> originals = newContents.Keys.ToDictionary( file => file, file => (File.ReadAllBytes( file ), File.GetLastWriteTimeUtc( file )) );
		List<(string OldPath, string NewPath, List<string> CreatedDirectories)> done = new();
		// [Claude] Undo the rewrites and the moves done so far when a move fails (e.g. `git mv` gets "Permission denied"
		// because some program holds the folder), because the rewritten links would point at paths that do not exist.
		// [Claude] Restoring a file that was never written is harmless, so a failure partway through the rewrites is
		// undone the same way.
		try
		{
			foreach( (string file, string content) in newContents )
				TextFiles.Write( file, content );
			foreach( (string oldPath, string newPath) in moves )
				done.Add( (oldPath, newPath, FileSystem.Move( vaultRoot, oldPath, newPath )) );
		}
		catch( Exception exception )
		{
			Undo( vaultRoot, done, originals );
			throw new ApplicationException( $"{exception.Message}\nThe move failed and was undone." );
		}

		// [Claude] Re-resolve every link and compare it with where it pointed before the move, mapped through the moves;
		// a link that was broken before must stay broken, and every other link must reach the moved copy of its target.
		Vault after = Vault.Load( vaultRoot );
		List<string> problems = Verifier.Compare( before, after, relocation );
		if( problems.Count > 0 )
		{
			foreach( string problem in problems )
				Console.Error.WriteLine( problem );
			Undo( vaultRoot, done, originals );
			throw new ApplicationException( $"{problems.Count} links would change their target; the move was undone." );
		}
		Console.WriteLine( $"Verified: all {after.Links.Count} links point where they pointed before." );
	}

	static void Undo( string vaultRoot, List<(string OldPath, string NewPath, List<string> CreatedDirectories)> done, Dictionary<string, (byte[] Bytes, DateTime Time)> originals )
	{
		foreach( (string oldPath, string newPath, List<string> createdDirectories) in Enumerable.Reverse( done ) )
		{
			FileSystem.Move( vaultRoot, newPath, oldPath );
			FileSystem.RemoveIfEmpty( createdDirectories );
		}
		Restore( originals );
	}

	static void Restore( Dictionary<string, (byte[] Bytes, DateTime Time)> originals )
	{
		foreach( (string file, (byte[] bytes, DateTime time)) in originals )
		{
			File.WriteAllBytes( file, bytes );
			File.SetLastWriteTimeUtc( file, time );
		}
	}
}

/// <summary>[Claude] Arranges the Garden in folders that follow the `parent` fields of its items: every area and every
/// project gets a folder of its own, named after it and holding its file, and every task goes into the `Tasks` folder
/// of the folder of its parent, or into `Tasks/Completed` when it has a `completed` date, whatever its `resolution`.
/// It is meant to be run again from time to time: an item already in its place is left alone, so a run moves only the
/// items that are new, have a new parent, or got completed.
/// The folder of an area or project is the folder it is in when that folder already has its name; otherwise a folder
/// of that name is made where its file is, so that the folder of a project stays next to where the project was.
/// Notes, and tasks whose parent is no area or project, are left where they are.
/// [Claude] All the items are moved at once, like the command `move` does for one: every link to them and in them is
/// rewritten, and the result is verified; when any link would change its target, nothing is moved.
/// The Garden stays folder-agnostic: nothing may depend on these folders, which are only a convenience.</summary>
static class GardenFolders
{
	sealed record Item( string File, string Name, HashSet<string> Tags, string? ParentFile, bool IsCompleted )
	{
		public bool IsAreaOrProject => Tags.Contains( "area" ) || Tags.Contains( "project" );
		public bool IsTask => Tags.Contains( "task" ) && !IsAreaOrProject;
	}

	public static int Run( string vaultRoot, bool dryRun )
	{
		string gardenRoot = Path.Combine( vaultRoot, "Garden" );
		List<Item> items = Directory.EnumerateFiles( gardenRoot, "*.md", SearchOption.AllDirectories )
			.Where( file => !Paths.IsExcluded( Path.GetRelativePath( vaultRoot, file ) ) )
			.Select( Load )
			.OfType<Item>()
			.ToList();
		Dictionary<string, Item> itemsByFile = items.ToDictionary( item => item.File, StringComparer.OrdinalIgnoreCase );

		List<(string From, string To)> moves = new();
		foreach( Item item in items )
		{
			string? target = null;
			if( item.IsAreaOrProject )
				target = Path.Combine( FolderOf( item ), item.Name + ".md" );
			else if( item.IsTask && item.ParentFile != null && itemsByFile.TryGetValue( item.ParentFile, out Item? parent ) && parent.IsAreaOrProject )
				target = Path.Combine( FolderOf( parent ), "Tasks", item.IsCompleted ? "Completed" : "", item.Name + ".md" );
			if( target != null && !string.Equals( Path.GetFullPath( target ), item.File, StringComparison.OrdinalIgnoreCase ) )
				moves.Add( (item.File, Path.GetFullPath( target )) );
		}

		// [Claude] Leave out a move whose destination is taken, by an existing file or by another move, because the two
		// items have the same name and one of them has to be renamed by hand.
		List<string> skipped = new();
		List<(string OldPath, string NewPath)> feasible = new();
		foreach( IGrouping<string, (string From, string To)> group in moves.GroupBy( move => move.To, StringComparer.OrdinalIgnoreCase ).OrderBy( group => group.Key, StringComparer.Ordinal ) )
			foreach( (string from, string to) in group )
				if( File.Exists( to ) || group.Count() > 1 )
					skipped.Add( $"{Path.GetRelativePath( gardenRoot, from )} -> {Path.GetRelativePath( gardenRoot, to )}: another item has the same name there" );
				else
					feasible.Add( (from, to) );

		foreach( string skip in skipped )
			Console.Error.WriteLine( $"not moved: {skip}" );
		if( feasible.Count > 0 )
		{
			Commands.MoveAll( vaultRoot, feasible, dryRun );
			if( !dryRun )
				RemoveEmptyFolders( gardenRoot );
		}
		Console.WriteLine( $"{feasible.Count} of {moves.Count} items {(dryRun ? "would be" : "were")} moved." );
		return skipped.Count == 0 ? 0 : 1;
	}

	static string FolderOf( Item item )
	{
		string folder = Path.GetDirectoryName( item.File )!;
		return Path.GetFileName( folder ).Equals( item.Name, StringComparison.OrdinalIgnoreCase ) ? folder : Path.Combine( folder, item.Name );
	}

	/// <summary>[Claude] Reads the `tags`, `parent` and `completed` fields from the front matter of a note; returns null
	/// for a note without front matter.</summary>
	static Item? Load( string file )
	{
		string content = TextFiles.Read( file ).Replace( "\r\n", "\n" );
		if( !content.StartsWith( "---\n" ) )
			return null;
		int end = content.IndexOf( "\n---", 4, StringComparison.Ordinal );
		if( end < 0 )
			return null;
		HashSet<string> tags = new( StringComparer.OrdinalIgnoreCase );
		string? parentFile = null;
		bool isCompleted = false;
		bool inTags = false;
		foreach( string line in content[4..end].Split( '\n' ) )
		{
			Match field = Regex.Match( line, @"^([A-Za-z-]+):\s*(.*)$" );
			if( field.Success )
			{
				string name = field.Groups[1].Value;
				string value = field.Groups[2].Value.Trim();
				inTags = name == "tags" && value.Length == 0;
				if( name == "tags" && value.StartsWith( '[' ) )
					foreach( string tag in value.Trim( '[', ']' ).Split( ',' ) )
						tags.Add( tag.Trim().Trim( '"', '\'', '#' ) );
				else if( name == "completed" )
					isCompleted = value.Trim( '"', '\'' ).Length > 0;
				else if( name == "parent" )
				{
					Match link = Regex.Match( value, @"\]\(<?([^)>]+)>?\)" );
					if( link.Success )
						parentFile = Path.GetFullPath( Uri.UnescapeDataString( link.Groups[1].Value ), Path.GetDirectoryName( file )! );
				}
				continue;
			}
			Match listEntry = Regex.Match( line, @"^\s+-\s*(.+)$" );
			if( inTags && listEntry.Success )
				tags.Add( listEntry.Groups[1].Value.Trim().Trim( '"', '\'', '#' ) );
		}
		return new Item( file, Path.GetFileNameWithoutExtension( file ), tags, parentFile, isCompleted );
	}

	static void RemoveEmptyFolders( string directory )
	{
		foreach( string subdirectory in Directory.EnumerateDirectories( directory ) )
			RemoveEmptyFolders( subdirectory );
		if( !Directory.EnumerateFileSystemEntries( directory ).Any() )
			Directory.Delete( directory );
	}
}

/// <summary>[Claude] Maps paths from before a move to after it.</summary>
sealed class Relocation
{
	// [Claude] Exact paths are looked up in a dictionary, and only moved folders are searched one by one, because a
	// batch moves hundreds of files and every link of the vault is mapped several times.
	readonly Dictionary<string, (string OldPath, string NewPath)> movesByOldPath = new( StringComparer.OrdinalIgnoreCase );
	readonly List<(string OldPath, string NewPath)> folderMoves = new();

	public Relocation( List<(string OldPath, string NewPath)> moves )
	{
		foreach( (string oldPath, string newPath) in moves )
		{
			movesByOldPath.Add( oldPath, (oldPath, newPath) );
			if( Directory.Exists( oldPath ) )
				folderMoves.Add( (oldPath, newPath) );
		}
	}

	public string Map( string path )
	{
		(string OldPath, string NewPath)? move = MoveOf( path );
		if( move == null )
			return path;
		return move.Value.NewPath + path[move.Value.OldPath.Length..];
	}

	/// <summary>[Claude] Returns the move that moves the path, itself or as part of a moved folder, if any.</summary>
	public (string OldPath, string NewPath)? MoveOf( string path )
	{
		if( movesByOldPath.TryGetValue( path, out (string OldPath, string NewPath) move ) )
			return move;
		foreach( (string oldPath, string newPath) in folderMoves )
			if( Paths.IsWithin( path, oldPath ) )
				return (oldPath, newPath);
		return null;
	}
}

static class Paths
{
	public static bool IsWithin( string path, string directory ) =>
		path.StartsWith( Path.TrimEndingDirectorySeparator( directory ) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase );

	public static bool IsExcluded( string relativePath ) =>
		relativePath.Split( Path.DirectorySeparatorChar ).Any( segment => segment is ".git" or ".obsidian" or ".trash" or "node_modules" or "public" or "resources" );
}

enum LinkKind { Markdown, Html, Wiki }

/// <summary>[Claude] Represents one link found in a note: where its target text sits in the file, and what it resolves
/// to.</summary>
sealed record Link( string SourceFile, int Index, int LineNumber, LinkKind Kind, int Start, int Length, string Target, string? ResolvedPath )
{
	public bool IsResolved => ResolvedPath != null;
}

sealed class Vault
{
	public required string Root { get; init; }
	public required List<string> Files { get; init; }
	public required List<Link> Links { get; init; }
	public required Dictionary<string, string> Contents { get; init; }

	public static Vault Load( string root )
	{
		List<string> allFiles = Directory.EnumerateFiles( root, "*", SearchOption.AllDirectories )
			.Where( file => !Paths.IsExcluded( Path.GetRelativePath( root, file ) ) )
			.ToList();
		List<string> notes = allFiles.Where( file => file.EndsWith( ".md", StringComparison.OrdinalIgnoreCase ) ).ToList();
		WikiResolver wikiResolver = new( root, allFiles );
		FileIndex index = new( root );
		Dictionary<string, string> contents = new( StringComparer.OrdinalIgnoreCase );
		List<Link> links = new();
		foreach( string note in notes )
		{
			string content = TextFiles.Read( note );
			contents.Add( note, content );
			links.AddRange( LinkParser.Parse( note, content, wikiResolver, index ) );
		}
		return new Vault { Root = root, Files = notes, Links = links, Contents = contents };
	}
}

/// <summary>[Claude] Finds the files and folders of the vault without regard to case, as Obsidian on Windows and macOS
/// does, so that the tool resolves links the same way on Linux.</summary>
sealed class FileIndex
{
	readonly Dictionary<string, string> entries = new( StringComparer.OrdinalIgnoreCase );

	public FileIndex( string root )
	{
		entries[Path.TrimEndingDirectorySeparator( root )] = Path.TrimEndingDirectorySeparator( root );
		foreach( string file in Directory.EnumerateFiles( root, "*", SearchOption.AllDirectories ) )
		{
			if( Path.GetRelativePath( root, file ).Split( Path.DirectorySeparatorChar ).Contains( ".git" ) )
				continue;
			entries.TryAdd( file, file );
			for( string? directory = Path.GetDirectoryName( file ); directory != null && Paths.IsWithin( directory, root ); directory = Path.GetDirectoryName( directory ) )
				if( !entries.TryAdd( directory, directory ) )
					break;
		}
	}

	/// <summary>[Claude] Returns the file or folder, spelled as on disk, or null if there is none.</summary>
	public string? Find( string path ) => entries.GetValueOrDefault( Path.TrimEndingDirectorySeparator( path ) );
}

/// <summary>[Claude] Resolves wiki links the way Obsidian does: a link names a file by its path relative to the vault
/// root, or by any trailing part of that path, with `.md` implied when the link has no extension.</summary>
sealed class WikiResolver( string root, List<string> allFiles )
{
	readonly List<(string File, string Key)> entries = allFiles.Select( file => (file, Path.GetRelativePath( root, file ).Replace( '\\', '/' )) ).ToList();

	public string? Resolve( string name )
	{
		string key = name.Replace( '\\', '/' ).TrimStart( '/' );
		if( key.Length == 0 )
			return null;
		string withExtension = Path.HasExtension( key ) ? key : key + ".md";
		List<string> matches = entries
			.Where( entry => entry.Key.Equals( withExtension, StringComparison.OrdinalIgnoreCase ) || entry.Key.EndsWith( "/" + withExtension, StringComparison.OrdinalIgnoreCase ) )
			.Select( entry => entry.File )
			.ToList();
		// [Claude] Obsidian picks the shortest path when several files match; the shortest is enough to tell resolved from
		// broken, and the verifier compares targets, so a change of pick would show up there.
		return matches.OrderBy( file => file.Length ).FirstOrDefault();
	}
}

static partial class LinkParser
{
	[GeneratedRegex( @"\[\[([^\[\]\n|#]*)(#[^\[\]\n|]*)?(\|[^\[\]\n]*)?\]\]" )]
	private static partial Regex WikiLinkRegex();

	[GeneratedRegex( @"\b(?:src|href)\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase )]
	private static partial Regex HtmlLinkRegex();

	// [Claude] A reference definition ends with its destination or with a title after it, as CommonMark requires,
	// because a line such as "[Claude]: Done on the server" (the prefix that marks the wording of Claude) is plain text,
	// not a definition of a link to "Done".
	[GeneratedRegex( @"^[ \t]{0,3}\[[^\]\^\n][^\]\n]*\]:[ \t]*(\S+)(?:[ \t]+(?:""[^""\n]*""|'[^'\n]*'|\([^)\n]*\)))?[ \t]*\r?$", RegexOptions.Multiline )]
	private static partial Regex ReferenceDefinitionRegex();

	[GeneratedRegex( @"^[A-Za-z][A-Za-z0-9+.-]*:" )]
	private static partial Regex SchemeRegex();

	public static IEnumerable<Link> Parse( string file, string content, WikiResolver wikiResolver, FileIndex index )
	{
		string masked = MaskCode( content );
		string directory = Path.GetDirectoryName( file )!;
		List<Link> links = new();
		void Add( LinkKind kind, int start, int length, string target, string? resolved ) =>
			links.Add( new Link( file, 0, LineNumberAt( content, start ), kind, start, length, target, resolved ) );

		for( int i = masked.IndexOf( "](", StringComparison.Ordinal ); i >= 0; i = masked.IndexOf( "](", i + 2, StringComparison.Ordinal ) )
		{
			(int start, int length)? span = MarkdownTargetSpan( masked, i + 2 );
			if( span == null )
				continue;
			string target = content.Substring( span.Value.start, span.Value.length );
			if( IsLocal( target ) )
				Add( LinkKind.Markdown, span.Value.start, span.Value.length, target, ResolveRelative( directory, target, index ) );
		}
		foreach( Match match in ReferenceDefinitionRegex().Matches( masked ) )
		{
			Group group = match.Groups[1];
			string target = content.Substring( group.Index, group.Length ).Trim( '<', '>' );
			if( IsLocal( target ) )
				Add( LinkKind.Markdown, group.Index, group.Length, content.Substring( group.Index, group.Length ), ResolveRelative( directory, target, index ) );
		}
		foreach( Match match in HtmlLinkRegex().Matches( masked ) )
		{
			Group group = match.Groups[1];
			string target = content.Substring( group.Index, group.Length );
			if( IsLocal( target ) )
				Add( LinkKind.Html, group.Index, group.Length, target, ResolveRelative( directory, target, index ) );
		}
		foreach( Match match in WikiLinkRegex().Matches( masked ) )
		{
			Group group = match.Groups[1];
			string target = content.Substring( group.Index, group.Length );
			if( target.Trim().Length > 0 )
				Add( LinkKind.Wiki, group.Index, group.Length, target, wikiResolver.Resolve( target.Trim() ) );
		}
		return links.OrderBy( link => link.Start ).Select( ( link, index ) => link with { Index = index } );
	}

	static bool IsLocal( string target )
	{
		string trimmed = target.Trim().Trim( '<', '>' );
		return trimmed.Length > 0 && !trimmed.StartsWith( '#' ) && !trimmed.StartsWith( '/' ) && !trimmed.StartsWith( "//" ) && !SchemeRegex().IsMatch( trimmed ) && !trimmed.Contains( "{{" );
	}

	public static (string Path, string Suffix) SplitSuffix( string target )
	{
		int suffixStart = target.IndexOfAny( ['#', '?'] );
		return suffixStart < 0 ? (target, "") : (target[..suffixStart], target[suffixStart..]);
	}

	public static string? ResolveRelative( string directory, string target, FileIndex index )
	{
		(string pathPart, _) = SplitSuffix( target.Trim().Trim( '<', '>' ) );
		if( pathPart.Length == 0 )
			return null;
		string decoded;
		try { decoded = Uri.UnescapeDataString( pathPart ); }
		catch( UriFormatException ) { decoded = pathPart; }
		// [Claude] Treat a backslash as a separator on every platform, because Obsidian on Windows does.
		decoded = decoded.Replace( '\\', '/' );
		string full;
		try { full = Path.TrimEndingDirectorySeparator( Path.GetFullPath( decoded, directory ) ); }
		catch( ArgumentException ) { return null; }
		string? found = index.Find( full );
		if( found != null )
			return found;
		// [Claude] Obsidian, like the render hook of Hugo sites, also accepts a link to a note without its ".md".
		return Path.HasExtension( full ) ? null : index.Find( full + ".md" );
	}

	// [Claude] Return the span of the destination of an inline link that starts at `position`, right after "](";
	// the destination is either in angle brackets or runs to the first unbalanced ")" on the same line, without a
	// trailing title in quotes.
	// [Claude] Spaces are allowed in it because Obsidian accepts them (`[x](My Note.md)`), although CommonMark does not.
	static (int, int)? MarkdownTargetSpan( string text, int position )
	{
		if( position < text.Length && text[position] == '<' )
		{
			int close = text.IndexOf( '>', position );
			int newline = text.IndexOf( '\n', position );
			return close < 0 || (newline >= 0 && newline < close) ? null : (position + 1, close - position - 1);
		}
		int depth = 0;
		int end = position;
		for( ; end < text.Length; end++ )
		{
			char c = text[end];
			if( c is '\n' or '\r' )
				return null;
			if( c == '(' )
				depth++;
			else if( c == ')' )
			{
				if( depth == 0 )
					break;
				depth--;
			}
		}
		if( end >= text.Length )
			return null;
		Match title = Regex.Match( text[position..end], @"\s+(""[^""]*""|'[^']*')\s*$" );
		int length = (title.Success ? title.Index : end - position);
		while( length > 0 && char.IsWhiteSpace( text[position + length - 1] ) )
			length--;
		return length > 0 && !char.IsWhiteSpace( text[position] ) ? (position, length) : null;
	}

	// [Claude] Blank out fenced code blocks and inline code spans (keeping every offset the same), so that text in code
	// that looks like a link is neither checked nor rewritten.
	static string MaskCode( string content )
	{
		char[] chars = content.ToCharArray();
		int offset = 0;
		string? fence = null;
		foreach( string line in content.Split( '\n' ) )
		{
			string trimmed = line.TrimStart();
			bool isFenceLine = trimmed.StartsWith( "```" ) || trimmed.StartsWith( "~~~" );
			if( fence == null && isFenceLine )
				fence = trimmed[..3];
			else if( fence != null && isFenceLine && trimmed.StartsWith( fence ) )
			{
				Blank( chars, offset, line.Length );
				fence = null;
			}
			if( fence != null )
				Blank( chars, offset, line.Length );
			else
				MaskInlineCode( chars, offset, line );
			offset += line.Length + 1;
		}
		return new string( chars );
	}

	static void MaskInlineCode( char[] chars, int offset, string line )
	{
		int i = 0;
		while( i < line.Length )
		{
			if( line[i] != '`' )
			{
				i++;
				continue;
			}
			int run = 0;
			while( i + run < line.Length && line[i + run] == '`' )
				run++;
			string ticks = new( '`', run );
			int close = line.IndexOf( ticks, i + run, StringComparison.Ordinal );
			if( close < 0 )
			{
				i += run;
				continue;
			}
			Blank( chars, offset + i, close + run - i );
			i = close + run;
		}
	}

	static void Blank( char[] chars, int start, int length )
	{
		for( int i = start; i < start + length; i++ )
			if( chars[i] != '\r' )
				chars[i] = ' ';
	}

	static int LineNumberAt( string content, int position )
	{
		int line = 1;
		for( int i = 0; i < position; i++ )
			if( content[i] == '\n' )
				line++;
		return line;
	}
}

static class Rewriter
{
	/// <summary>[Claude] Returns the new content of every note whose links must change, keyed by its path before the
	/// move.</summary>
	public static Dictionary<string, string> Rewrite( Vault vault, Relocation relocation )
	{
		Dictionary<string, string> result = new( StringComparer.OrdinalIgnoreCase );
		foreach( IGrouping<string, Link> group in vault.Links.Where( link => link.IsResolved ).GroupBy( link => link.SourceFile, StringComparer.OrdinalIgnoreCase ) )
		{
			string content = vault.Contents[group.Key];
			StringBuilder builder = new( content );
			bool changed = false;
			foreach( Link link in group.OrderByDescending( link => link.Start ) )
			{
				string? replacement = NewTarget( link, relocation, vault.Root );
				if( replacement == null || replacement == link.Target )
					continue;
				builder.Remove( link.Start, link.Length ).Insert( link.Start, replacement );
				changed = true;
			}
			if( changed )
				result.Add( group.Key, builder.ToString() );
		}
		return result;
	}

	static string? NewTarget( Link link, Relocation relocation, string vaultRoot )
	{
		string oldTarget = link.ResolvedPath!;
		string newTarget = relocation.Map( oldTarget );
		string newSourceDirectory = Path.GetDirectoryName( relocation.Map( link.SourceFile ) )!;
		// [Claude] A wiki link by bare name stays as written while the file name stays the same; if the move makes the
		// name resolve to another file, the verifier catches it.
		if( link.Kind == LinkKind.Wiki )
		{
			bool bareNameKept = !link.Target.Contains( '/' ) && !link.Target.Contains( '\\' ) && Path.GetFileName( oldTarget ).Equals( Path.GetFileName( newTarget ), StringComparison.OrdinalIgnoreCase );
			return newTarget == oldTarget || bareNameKept ? null : NewWikiTarget( link.Target, newTarget, vaultRoot );
		}
		bool angle = link.Target.StartsWith( '<' );
		string raw = angle ? link.Target[1..^1] : link.Target;
		(string oldPathPart, string suffix) = LinkParser.SplitSuffix( raw );
		// [Claude] Keep the link as written when it still reaches the moved target from the moved note, as links inside
		// a moved folder do.
		string decodedOldPath;
		try { decodedOldPath = Uri.UnescapeDataString( oldPathPart ); }
		catch( UriFormatException ) { decodedOldPath = oldPathPart; }
		if( string.Equals( Path.TrimEndingDirectorySeparator( Path.GetFullPath( decodedOldPath, newSourceDirectory ) ), newTarget, StringComparison.OrdinalIgnoreCase ) )
			return null;
		// [Claude] Prefer the link as written with only the renamed segment replaced (so that `../../2025/x` stays in that
		// form instead of becoming `../x`), when that still reaches the target; otherwise compute the shortest relative
		// path, as Obsidian does.
		(string OldPath, string NewPath)? move = relocation.MoveOf( oldTarget );
		string oldName = move == null ? "" : Path.GetFileName( move.Value.OldPath );
		string newName = move == null ? "" : Path.GetFileName( move.Value.NewPath );
		List<string> segments = decodedOldPath.Split( '/' ).ToList();
		int renamedSegment = move == null ? -1 : segments.FindIndex( segment => segment.Equals( oldName, StringComparison.OrdinalIgnoreCase ) || segment.Equals( Path.GetFileNameWithoutExtension( oldName ), StringComparison.OrdinalIgnoreCase ) );
		string relative = Path.GetRelativePath( newSourceDirectory, newTarget ).Replace( '\\', '/' );
		if( renamedSegment >= 0 )
		{
			segments[renamedSegment] = segments[renamedSegment].Equals( oldName, StringComparison.OrdinalIgnoreCase ) ? newName : Path.GetFileNameWithoutExtension( newName );
			string candidate = string.Join( '/', segments );
			if( string.Equals( Path.TrimEndingDirectorySeparator( Path.GetFullPath( candidate, newSourceDirectory ) ), newTarget, StringComparison.OrdinalIgnoreCase ) )
				relative = candidate.TrimEnd( '/' );
		}
		if( oldPathPart.StartsWith( "./" ) && !relative.StartsWith( "../" ) && !relative.StartsWith( "./" ) )
			relative = "./" + relative;
		if( oldPathPart.EndsWith( '/' ) )
			relative += "/";
		if( !Path.HasExtension( decodedOldPath ) && relative.EndsWith( ".md", StringComparison.OrdinalIgnoreCase ) )
			relative = relative[..^3];
		// [Claude] Spaces become %20, as Obsidian writes them, unless the link was written with raw spaces.
		bool encoded = oldPathPart.Contains( '%' ) || (!angle && link.Kind == LinkKind.Markdown && !oldPathPart.Contains( ' ' ));
		if( encoded )
			relative = relative.Replace( "%", "%25" ).Replace( " ", "%20" );
		// [Claude] Encode "#" in the path in every form of link, because a raw "#" starts the fragment, so a file name such
		// as "Replace bash build scripts with C#.md" would otherwise lose its end.
		relative = relative.Replace( "#", "%23" );
		string result = relative + suffix;
		return angle ? "<" + result + ">" : result;
	}

	// [Claude] Keep the form of the wiki link: a bare name stays a bare name (when the new name is unique in the vault),
	// a path stays a path relative to the vault root, and an omitted ".md" stays omitted.
	static string NewWikiTarget( string target, string newTarget, string vaultRoot )
	{
		bool hasPath = target.Contains( '/' ) || target.Contains( '\\' );
		bool hasExtension = Path.HasExtension( target.Trim() );
		string name = hasPath ? Path.GetRelativePath( vaultRoot, newTarget ).Replace( '\\', '/' ) : Path.GetFileName( newTarget );
		if( !hasExtension && name.EndsWith( ".md", StringComparison.OrdinalIgnoreCase ) )
			name = name[..^3];
		return name;
	}
}

static partial class Aliases
{
	[GeneratedRegex( @"^aliases:[ \t]*\r?$", RegexOptions.Multiline )]
	private static partial Regex AliasesKeyRegex();

	/// <summary>[Claude] Adds the old address to the `aliases` of every Hugo page bundle whose folder name the move
	/// changes, updating <paramref name="newContents"/>, and returns the notes it changed.
	/// The Hugo sites, and the permalinks of their sections, come from the settings of the vault.</summary>
	public static List<string> Add( Vault vault, Relocation relocation, Dictionary<string, string> newContents )
	{
		List<string> changed = new();
		foreach( HugoSite site in VaultSettings.Load( vault.Root ).HugoSites )
		{
			string contentRoot = Path.GetFullPath( site.Content, vault.Root );
			foreach( string note in vault.Files.Where( file => Path.GetFileName( file ).Equals( "index.md", StringComparison.OrdinalIgnoreCase ) ) )
			{
				string bundle = Path.GetDirectoryName( note )!;
				string newBundle = relocation.Map( bundle );
				if( !Paths.IsWithin( bundle, contentRoot ) || Path.GetFileName( bundle ).Equals( Path.GetFileName( newBundle ), StringComparison.OrdinalIgnoreCase ) )
					continue;
				string section = Path.GetRelativePath( contentRoot, bundle ).Split( Path.DirectorySeparatorChar )[0];
				if( !Paths.IsWithin( newBundle, Path.Combine( contentRoot, section ) ) )
					throw new ApplicationException( $"Moving {bundle} out of the '{section}' section changes its URL scheme; do that by hand." );
				if( !site.Permalinks.TryGetValue( section, out string? permalink ) )
					throw new ApplicationException( $"The settings give no permalink for the section '{section}' of {bundle}; add the alias by hand." );
				string alias = permalink.Replace( ":contentbasename", Path.GetFileName( bundle ), StringComparison.Ordinal );
				if( alias.Contains( ':' ) )
					throw new ApplicationException( $"The permalink '{permalink}' has a placeholder other than :contentbasename; add the alias of {bundle} by hand." );
				string content = newContents.TryGetValue( note, out string? rewritten ) ? rewritten : vault.Contents[note];
				newContents[note] = WithAlias( content, alias, note );
				changed.Add( note );
			}
		}
		return changed;
	}

	static string WithAlias( string content, string alias, string note )
	{
		string newline = content.Contains( "\r\n" ) ? "\r\n" : "\n";
		if( !content.StartsWith( "---" ) )
			throw new ApplicationException( $"{note} has no YAML front matter; add the alias {alias} by hand." );
		int frontMatterEnd = content.IndexOf( newline + "---", 3, StringComparison.Ordinal );
		if( frontMatterEnd < 0 )
			throw new ApplicationException( $"{note} has unterminated front matter." );
		string frontMatter = content[..frontMatterEnd];
		if( frontMatter.Contains( alias ) )
			return content;
		Match key = AliasesKeyRegex().Match( frontMatter );
		if( !key.Success )
		{
			if( Regex.IsMatch( frontMatter, @"^aliases:", RegexOptions.Multiline ) )
				throw new ApplicationException( $"{note} has `aliases:` in a form this tool does not handle; add {alias} by hand." );
			return content.Insert( frontMatterEnd, $"{newline}aliases:{newline}  - {alias}" );
		}
		// [Claude] Append after the last list item that follows the `aliases:` key.
		int insertAt = key.Index + key.Length;
		string indent = "  ";
		foreach( Match item in Regex.Matches( frontMatter[insertAt..], @"\G\n([ \t]+)-[^\n]*" ) )
		{
			insertAt += item.Length;
			indent = item.Groups[1].Value;
		}
		if( frontMatter[insertAt - 1] == '\r' )
			insertAt--;
		return content.Insert( insertAt, $"{newline}{indent}- {alias}" );
	}
}

static class Verifier
{
	/// <summary>[Claude] Returns one line for every link whose target after the move is not the moved copy of its
	/// target before the move.</summary>
	public static List<string> Compare( Vault before, Vault after, Relocation relocation )
	{
		ILookup<string, Link> afterBySource = after.Links.ToLookup( link => link.SourceFile, StringComparer.OrdinalIgnoreCase );
		List<string> problems = new();
		foreach( IGrouping<string, Link> group in before.Links.GroupBy( link => link.SourceFile, StringComparer.OrdinalIgnoreCase ) )
		{
			string newSource = relocation.Map( group.Key );
			List<Link> oldLinks = group.OrderBy( link => link.Index ).ToList();
			List<Link> newLinks = afterBySource[newSource].OrderBy( link => link.Index ).ToList();
			if( oldLinks.Count != newLinks.Count )
			{
				problems.Add( $"{newSource}: {oldLinks.Count} links before, {newLinks.Count} after." );
				continue;
			}
			for( int i = 0; i < oldLinks.Count; i++ )
			{
				string? expected = oldLinks[i].ResolvedPath == null ? null : relocation.Map( oldLinks[i].ResolvedPath! );
				string? actual = newLinks[i].ResolvedPath;
				if( !string.Equals( expected, actual, StringComparison.OrdinalIgnoreCase ) )
					problems.Add( $"{newSource}({newLinks[i].LineNumber}): '{newLinks[i].Target}' resolves to {actual ?? "nothing"}, expected {expected ?? "nothing"}." );
			}
		}
		HashSet<string> movedBefore = before.Files.Select( relocation.Map ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		int newNotes = after.Files.Count( file => !movedBefore.Contains( file ) );
		if( newNotes > 0 )
			problems.Add( $"{newNotes} notes appeared that were not there before the move." );
		return problems;
	}
}

sealed record HugoSite( string Content, Dictionary<string, string> Permalinks );

/// <summary>[Claude] Represents the settings of a vault, which are kept in the file `.vault-links.json` at the root of
/// the vault, so that they travel with it; a vault without that file has no settings.</summary>
sealed record VaultSettings( List<HugoSite> HugoSites )
{
	public static VaultSettings Load( string vaultRoot )
	{
		string file = Path.Combine( vaultRoot, ".vault-links.json" );
		if( !File.Exists( file ) )
			return new VaultSettings( [] );
		using JsonDocument document = Settings.Parse( file );
		List<HugoSite> sites = new();
		if( document.RootElement.TryGetProperty( "hugoSites", out JsonElement hugoSites ) )
			foreach( JsonElement site in hugoSites.EnumerateArray() )
				sites.Add( new HugoSite( site.GetProperty( "content" ).GetString()!,
					site.GetProperty( "permalinks" ).EnumerateObject().ToDictionary( entry => entry.Name, entry => entry.Value.GetString()! ) ) );
		return new VaultSettings( sites );
	}
}

/// <summary>[Claude] Represents the settings of the user, which are kept in the file `.vault-links.json` in the home
/// folder of the user, because they name folders of the machine; a machine without that file has no settings.</summary>
sealed record UserSettings( List<string> MentionFolders, List<string> SkippedFolderNames )
{
	public static UserSettings Load()
	{
		string home = Environment.GetFolderPath( Environment.SpecialFolder.UserProfile );
		string file = Path.Combine( home, ".vault-links.json" );
		if( !File.Exists( file ) )
			return new UserSettings( [], [] );
		using JsonDocument document = Settings.Parse( file );
		List<string> Strings( string name ) => document.RootElement.TryGetProperty( name, out JsonElement array )
			? array.EnumerateArray().Select( element => element.GetString()! ).ToList()
			: [];
		// [Claude] Resolve "~" and relative folders against the home folder, so that one settings file can serve every
		// machine that lays out the home folder the same way.
		List<string> folders = Strings( "mentionFolders" )
			.Select( folder => Path.GetFullPath( Path.Combine( home, folder.StartsWith( '~' ) ? folder[1..].TrimStart( '/', '\\' ) : folder ) ) )
			.ToList();
		return new UserSettings( folders, Strings( "skippedFolderNames" ) );
	}
}

static class Settings
{
	public static JsonDocument Parse( string file )
	{
		try
		{
			return JsonDocument.Parse( File.ReadAllText( file ), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true } );
		}
		catch( JsonException exception )
		{
			throw new ApplicationException( $"{file}: {exception.Message}" );
		}
	}
}

static class OutsideMentions
{
	static readonly HashSet<string> textExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".md", ".cs", ".bat", ".cmd", ".ps1", ".sh", ".html", ".yaml", ".yml", ".toml", ".json", ".txt", ".xml", ".csproj", ".props", ".targets", ".scss", ".css", ".js",
	};
	static readonly string[] skippedDirectories = [".git", ".vs", "bin", "obj", "node_modules", "public", "resources", "temp", "cache"];

	/// <summary>[Claude] Lists the places that still mention the old name after the move, for a person to check: plain
	/// text in the notes (the rewritten links no longer contain it), the state files of Obsidian, and the folders that
	/// the settings of the user name.
	/// It changes none of them.</summary>
	public static void Report( string vaultRoot, string oldPath )
	{
		UserSettings settings = UserSettings.Load();
		HashSet<string> skipped = new( skippedDirectories.Concat( settings.SkippedFolderNames ), StringComparer.OrdinalIgnoreCase );
		// [Claude] Search for the parent folder and name together, and for the name alone only when it is long enough to
		// be distinctive, so that a short name like "Research" does not match every sentence that uses the word.
		const int distinctiveNameLength = 16;
		string subject = Path.GetFileName( oldPath ).Equals( "index.md", StringComparison.OrdinalIgnoreCase ) ? Path.GetDirectoryName( oldPath )! : oldPath;
		string name = Path.GetFileName( subject );
		string parent = Path.GetFileName( Path.GetDirectoryName( subject )! );
		List<string> needles = [$"{parent}/{name}", $"{parent}\\{name}"];
		if( name.Length >= distinctiveNameLength )
			needles.Add( name );
		needles.AddRange( needles.Select( needle => needle.Replace( " ", "%20" ) ).ToList() );
		List<string> hits = new();
		// [Claude] Skip a root that does not exist on this machine, because enumerating it would throw after the move has
		// already succeeded.
		foreach( string root in settings.MentionFolders.Prepend( vaultRoot ).Distinct( StringComparer.OrdinalIgnoreCase ).Where( Directory.Exists ) )
			foreach( string file in Enumerate( root, skipped ).Where( file => root.Equals( vaultRoot, StringComparison.OrdinalIgnoreCase ) || !Paths.IsWithin( file, vaultRoot ) ) )
			{
				if( !textExtensions.Contains( Path.GetExtension( file ) ) || new FileInfo( file ).Length > 5_000_000 )
					continue;
				string[] lines = File.ReadAllLines( file );
				for( int i = 0; i < lines.Length; i++ )
					if( needles.Any( needle => lines[i].Contains( needle, StringComparison.OrdinalIgnoreCase ) ) && !IsAliasLine( lines[i], name ) )
						hits.Add( $"{file}({i + 1})" );
			}
		if( hits.Count == 0 )
		{
			Console.WriteLine( $"Nothing else mentions '{name}'." );
			return;
		}
		Console.WriteLine( $"Other mentions of '{name}', not changed:" );
		foreach( string hit in hits.Take( 100 ) )
			Console.WriteLine( "  " + hit );
		if( hits.Count > 100 )
			Console.WriteLine( $"  and {hits.Count - 100} more" );
	}

	// [Claude] Skip the alias that a move adds to a page bundle, because it is meant to keep the old name.
	static bool IsAliasLine( string line, string name )
	{
		string trimmed = line.Trim();
		return trimmed.StartsWith( "- /", StringComparison.Ordinal ) && trimmed.EndsWith( $"/{name}/", StringComparison.OrdinalIgnoreCase );
	}

	static IEnumerable<string> Enumerate( string directory, HashSet<string> skipped )
	{
		foreach( string file in Directory.EnumerateFiles( directory ) )
			yield return file;
		foreach( string subdirectory in Directory.EnumerateDirectories( directory ) )
		{
			string name = Path.GetFileName( subdirectory );
			if( skipped.Contains( name ) )
				continue;
			foreach( string file in Enumerate( subdirectory, skipped ) )
				yield return file;
		}
	}
}

static class FileSystem
{
	// [Claude] Move with `git mv` when the vault repository tracks the path, so that git records a rename; otherwise
	// move on disk.
	/// <summary>[Claude] Moves the file or folder, and returns the folders it had to create for the destination, outermost
	/// first.</summary>
	public static List<string> Move( string repositoryRoot, string from, string to )
	{
		List<string> createdDirectories = new();
		for( string? directory = Path.GetDirectoryName( to ); directory != null && !Directory.Exists( directory ); directory = Path.GetDirectoryName( directory ) )
			createdDirectories.Insert( 0, directory );
		Directory.CreateDirectory( Path.GetDirectoryName( to )! );
		try
		{
			MoveEntry( repositoryRoot, from, to );
		}
		catch
		{
			RemoveIfEmpty( createdDirectories );
			throw;
		}
		return createdDirectories;
	}

	public static void RemoveIfEmpty( List<string> directories )
	{
		foreach( string directory in Enumerable.Reverse( directories ) )
			if( Directory.Exists( directory ) && !Directory.EnumerateFileSystemEntries( directory ).Any() )
				Directory.Delete( directory );
	}

	static void MoveEntry( string repositoryRoot, string from, string to )
	{
		if( Git( repositoryRoot, "ls-files", "--error-unmatch", from ).ExitCode == 0 )
		{
			(int exitCode, string error) = Git( repositoryRoot, "mv", from, to );
			if( exitCode != 0 )
				throw new ApplicationException( $"git mv failed: {from} -> {to}\n{error.TrimEnd()}" );
			return;
		}
		if( Directory.Exists( from ) )
			Directory.Move( from, to );
		else
			File.Move( from, to );
	}

	static (int ExitCode, string Error) Git( string repositoryRoot, params string[] arguments )
	{
		ProcessStartInfo info = new( "git" ) { WorkingDirectory = repositoryRoot, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
		// [Claude] Some media files of the blog have paths longer than 260 characters, which git on Windows refuses
		// unless core.longpaths is on.
		info.ArgumentList.Add( "-c" );
		info.ArgumentList.Add( "core.longpaths=true" );
		foreach( string argument in arguments )
			info.ArgumentList.Add( argument );
		using Process process = Process.Start( info )!;
		process.StandardOutput.ReadToEnd();
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		return (process.ExitCode, error);
	}
}

static class TextFiles
{
	static readonly byte[] bom = [0xEF, 0xBB, 0xBF];
	static readonly HashSet<string> filesWithBom = new( StringComparer.OrdinalIgnoreCase );

	public static string Read( string file )
	{
		byte[] bytes = File.ReadAllBytes( file );
		bool hasBom = bytes.AsSpan().StartsWith( bom );
		if( hasBom )
			filesWithBom.Add( file );
		return new UTF8Encoding( false ).GetString( bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0) );
	}

	public static void Write( string file, string content ) =>
		File.WriteAllText( file, content, new UTF8Encoding( filesWithBom.Contains( file ) ) );
}
