using System.Collections.Generic;
using System.Linq;
using MikeNakis.Kit.Extensions;
using MikeNakis.Kit.FileSystem;
using SixLabors.Fonts;
using Sys = System;
using SysBuffers = System.Buffers.Binary;
using SysGlob = System.Globalization;
using SysNumerics = System.Numerics;
using SysText = System.Text;
using SysXmlLinq = System.Xml.Linq;

// [Claude] Converts the text of SVG files to paths, so that the published SVGs look the same everywhere, whatever fonts
// [Claude] the viewer has installed.
// [Claude] Only the subset of SVG text that the blog uses is supported; anything else is refused with an error naming the
// [Claude] file and the text, so that it cannot be published looking different from what was seen while editing.
static class SvgTextToPaths
{
	static readonly SysXmlLinq.XNamespace svgNamespace = "http://www.w3.org/2000/svg";
	static readonly SysXmlLinq.XName textName = svgNamespace + "text";
	static readonly SysXmlLinq.XName tspanName = svgNamespace + "tspan";
	static readonly HashSet<SysXmlLinq.XName> ignoredChildNames = new[] { "title", "desc", "metadata" }.Select( name => svgNamespace + name ).ToHashSet();
	static readonly HashSet<SysXmlLinq.XName> flowElementNames = new[] { "flowRoot", "flowPara", "flowSpan", "flowDiv", "flowRegion" }.Select( name => svgNamespace + name ).ToHashSet();

	// [Claude] The font files are committed next to the source code, and copied to the output directory by the project
	// [Claude] file, so that the conversion does not depend on the fonts installed on the machine.
	static readonly DirectoryPath fontsDirectoryPath = DirectoryPath.FromAbsolutePath( Sys.AppContext.BaseDirectory ).Directory( "Fonts" );

	// [Claude] The table of font files is built from the files themselves, keyed by the style that each file declares.
	// [Claude] Only the styles that the blog uses have font files, so text in any other style is refused, naming the file
	// [Claude] and the text; to support the style, add its static font file to the Fonts directory, from the Google Fonts
	// [Claude] download of the family, and list it in the README.md of the Fonts directory.
	static readonly Dictionary<(string Family, int Weight, bool Italic), FilePath> fontFiles = loadFontFiles();

	static readonly Dictionary<(string Family, int Weight, bool Italic), FontFamily> fontFamiliesByStyle = new();

	/// <summary>
	/// The font families that the font files belong to; text in any other family cannot be converted.
	/// </summary>
	public static IReadOnlyCollection<string> FontFamilies { get; } = fontFiles.Keys.Select( key => key.Family ).Distinct().Order( Sys.StringComparer.Ordinal ).Collect();

	// [Claude] These properties only affect how text is laid out, so they are removed from the elements that replace the
	// [Claude] text elements, while all other properties (fill, stroke, opacity, etc.) are kept.
	static readonly HashSet<string> textPropertyNames = new()
	{
		"font", "font-family", "font-size", "font-size-adjust", "font-weight", "font-style", "font-stretch", "font-variant",
		"font-variant-ligatures", "font-variant-caps", "font-variant-numeric", "font-variant-east-asian",
		"font-variant-alternates", "font-variant-position", "font-feature-settings", "font-variation-settings",
		"font-kerning", "-inkscape-font-specification", "line-height", "text-align", "text-anchor", "text-indent",
		"text-transform", "text-orientation", "writing-mode", "direction", "unicode-bidi", "letter-spacing",
		"word-spacing", "white-space", "dominant-baseline", "alignment-baseline", "baseline-shift", "shape-inside",
		"shape-padding", "shape-margin", "shape-subtract", "inline-size", "text-decoration", "text-decoration-line",
		"text-decoration-style", "text-decoration-color", "glyph-orientation-horizontal", "glyph-orientation-vertical"
	};

	static readonly HashSet<string> positionAttributeNames = new() { "x", "y", "dx", "dy", "rotate", "textLength", "lengthAdjust" };

	// [Claude] Each property listed here must have one of the listed values in effect on every piece of text, because the
	// [Claude] converter implements only the default behavior of the property.
	static readonly (string Name, string[] AllowedValues)[] restrictedProperties =
	{
		("letter-spacing", new[] { "normal", "0", "0px" }),
		("word-spacing", new[] { "normal", "0", "0px" }),
		("baseline-shift", new[] { "baseline", "0", "0px" }),
		("dominant-baseline", new[] { "auto", "alphabetic" }),
		("alignment-baseline", new[] { "auto", "baseline", "alphabetic" }),
		("writing-mode", new[] { "lr", "lr-tb", "horizontal-tb" }),
		("direction", new[] { "ltr" }),
		("text-decoration", new[] { "none" }),
		("text-decoration-line", new[] { "none" }),
		("text-transform", new[] { "none" }),
		("font-variant", new[] { "normal" }),
		("font-variant-ligatures", new[] { "normal" }),
		("font-variant-caps", new[] { "normal" }),
		("font-variant-numeric", new[] { "normal" }),
		("font-variant-east-asian", new[] { "normal" }),
		("font-feature-settings", new[] { "normal" }),
		("font-kerning", new[] { "auto", "normal" }),
		("shape-inside", new[] { "none" }),
		("inline-size", new[] { "0", "0px", "auto" }),
		("fill-rule", new[] { "nonzero" }),
	};

	sealed class Character
	{
		public readonly char Value;
		public readonly SysXmlLinq.XElement Element;
		public readonly bool Collapsible;
		public float? X;
		public float? Y;

		public Character( char value, SysXmlLinq.XElement element, bool collapsible )
		{
			Value = value;
			Element = element;
			Collapsible = collapsible;
		}
	}

	sealed class Run
	{
		public readonly SysXmlLinq.XElement Element;
		public readonly List<(char Verb, SysNumerics.Vector2[] Points)> Commands;

		public Run( SysXmlLinq.XElement element, List<(char Verb, SysNumerics.Vector2[] Points)> commands )
		{
			Element = element;
			Commands = commands;
		}
	}

	/// <summary>
	/// Returns the SVG with every text element replaced by a group of paths, or adds to the errors a message for each piece
	/// of text that uses something the converter does not support.
	/// </summary>
	public static string Convert( FilePath filePath, string svgText, ICollection<string> errors )
	{
		SysXmlLinq.XDocument document = SysXmlLinq.XDocument.Parse( svgText, SysXmlLinq.LoadOptions.PreserveWhitespace );
		SysXmlLinq.XElement root = document.Root.OrThrow();
		foreach( SysXmlLinq.XElement element in root.Descendants().Where( e => flowElementNames.Contains( e.Name ) && !e.Ancestors().Any( a => flowElementNames.Contains( a.Name ) ) ) )
			errors.Add( $"'{filePath}': flowed text '{element.Value.Trim()}' is not supported, because it is not standard SVG; convert it to plain text in Inkscape" );
		foreach( SysXmlLinq.XElement element in root.Descendants( svgNamespace + "textPath" ) )
			errors.Add( $"'{filePath}': text on a path '{element.Value.Trim()}' is not supported" );
		foreach( SysXmlLinq.XElement textElement in root.Descendants( textName ).Collect() )
		{
			SysXmlLinq.XElement? replacement = convertTextElement( filePath, textElement, errors );
			if( replacement != null )
				textElement.ReplaceWith( replacement );
		}
		string declaration = document.Declaration == null ? "" : document.Declaration + "\n";
		return declaration + document.ToString( SysXmlLinq.SaveOptions.DisableFormatting );
	}

	static SysXmlLinq.XElement? convertTextElement( FilePath filePath, SysXmlLinq.XElement textElement, ICollection<string> errors )
	{
		int errorCount = errors.Count;
		string fullText = textElement.Value.Trim();
		void addError( string message ) => errors.Add( $"'{filePath}': text '{fullText}' {message}" );

		List<Character> characters = new();
		Dictionary<SysXmlLinq.XElement, (int Start, int End)> ranges = new();
		collectCharacters( textElement, characters, ranges, addError );

		// [Claude] Strip the trailing whitespace, which is the only part of white space handling that cannot be done while
		// [Claude] collecting, because only the end of the whole text tells which spaces are trailing.
		while( characters.Count > 0 && characters[^1].Collapsible && characters[^1].Value == ' ' )
			characters.RemoveAt( characters.Count - 1 );

		// [Claude] Assign the absolute positions, outer elements first, so that the positions of an inner element override
		// [Claude] those of the elements that contain it.
		foreach( SysXmlLinq.XElement element in textElement.DescendantsAndSelf().Where( ranges.ContainsKey ) )
		{
			foreach( string name in new[] { "dx", "dy", "rotate" } )
				if( element.Attribute( name ) != null )
					addError( $"uses the '{name}' attribute, which is not supported" );
			if( element != textElement && (element.Attribute( "textLength" ) != null || element.Attribute( "lengthAdjust" ) != null) )
				addError( "uses textLength on a tspan, which is not supported" );
			(int start, int end) = ranges[element];
			float[]? xs = parseLengthList( element.Attribute( "x" )?.Value, addError );
			float[]? ys = parseLengthList( element.Attribute( "y" )?.Value, addError );
			for( int index = 0; xs != null && index < xs.Length && start + index < Sys.Math.Min( end, characters.Count ); index++ )
				characters[start + index].X = xs[index];
			for( int index = 0; ys != null && index < ys.Length && start + index < Sys.Math.Min( end, characters.Count ); index++ )
				characters[start + index].Y = ys[index];
		}

		foreach( SysXmlLinq.XElement element in characters.Select( c => c.Element ).Distinct() )
			foreach( (string name, string[] allowedValues) in restrictedProperties )
			{
				string? value = Helpers.GetEffectiveProperty( element, name );
				if( value != null && !allowedValues.Contains( value ) )
					addError( $"uses {name} {value}, which is not supported" );
			}

		float? textLength = null;
		if( textElement.Attribute( "textLength" ) != null )
		{
			textLength = parseLength( textElement.Attribute( "textLength" )!.Value, addError );
			if( textElement.Attribute( "lengthAdjust" )?.Value != "spacingAndGlyphs" )
				addError( "uses textLength without lengthAdjust=\"spacingAndGlyphs\", which is not supported" );
		}

		if( errors.Count > errorCount )
			return null;

		// [Claude] Lay out the text in chunks, each of which starts at a character with an absolute position, and is
		// [Claude] anchored as a whole according to the text-anchor in effect on its first character.
		List<Run> runs = new();
		float penX = 0;
		float penY = 0;
		int chunkCount = 0;
		for( int chunkStart = 0; chunkStart < characters.Count; chunkCount++ )
		{
			int chunkEnd = chunkStart + 1;
			while( chunkEnd < characters.Count && characters[chunkEnd].X == null && characters[chunkEnd].Y == null )
				chunkEnd++;
			float startX = characters[chunkStart].X ?? penX;
			float startY = characters[chunkStart].Y ?? penY;
			float advance = 0;
			int firstRunIndex = runs.Count;
			for( int runStart = chunkStart; runStart < chunkEnd; )
			{
				int runEnd = runStart + 1;
				while( runEnd < chunkEnd && characters[runEnd].Element == characters[runStart].Element )
					runEnd++;
				SysXmlLinq.XElement element = characters[runStart].Element;
				Font? font = getFont( element, addError );
				if( font == null )
					return null;
				// [Claude] Lay out spaces as no-break spaces, which look the same, because the layout engine leaves out
				// [Claude] the advance of trailing spaces, while a run of an SVG text continues after them.
				string runText = string.Concat( characters.Skip( runStart ).Take( runEnd - runStart ).Select( c => c.Value == ' ' ? ' ' : c.Value ) );
				TextOptions options = new( font ) { KerningMode = KerningMode.Standard, HintingMode = HintingMode.None, WrappingLength = -1 };
				// [Claude] Place the baseline at the current position.
				// [Claude] The layout engine puts the baseline below the origin by the ascender minus half of the amount by
				// [Claude] which the line height exceeds the em size, so the origin is moved up by that much.
				HorizontalMetrics metrics = font.FontMetrics.HorizontalMetrics;
				float baselineOffset = (metrics.Ascender - (metrics.LineHeight - font.FontMetrics.UnitsPerEm) / 2f) * font.Size / font.FontMetrics.UnitsPerEm;
				options.Origin = new SysNumerics.Vector2( startX + advance, startY - baselineOffset );
				PathRecorder recorder = new();
				TextRenderer.RenderTextTo( recorder, runText, options );
				if( recorder.MissingGlyph )
					addError( $"has a character that font '{font.Name}' does not have" );
				advance += TextMeasurer.MeasureAdvance( runText, options ).Width;
				runs.Add( new Run( element, recorder.Commands ) );
				runStart = runEnd;
			}
			float scale = 1;
			if( textLength != null && advance > 0 )
			{
				scale = textLength.Value / advance;
				advance = textLength.Value;
			}
			string anchor = Helpers.GetEffectiveProperty( characters[chunkStart].Element, "text-anchor" ) ?? "start";
			float shift = anchor switch
			{
				"start" => 0,
				"middle" => -advance / 2,
				"end" => -advance,
				_ => float.NaN
			};
			if( float.IsNaN( shift ) )
			{
				addError( $"uses text-anchor {anchor}, which is not supported" );
				return null;
			}
			for( int runIndex = firstRunIndex; runIndex < runs.Count; runIndex++ )
				foreach( (char _, SysNumerics.Vector2[] points) in runs[runIndex].Commands )
					for( int index = 0; index < points.Length; index++ )
						points[index].X = startX + (points[index].X - startX) * scale + shift;
			penX = startX + advance + shift;
			penY = startY;
			chunkStart = chunkEnd;
		}
		if( textLength != null && chunkCount > 1 )
			addError( "uses textLength on text with more than one absolute position, which is not supported" );
		if( errors.Count > errorCount )
			return null;

		// [Claude] Build a group for the text element and for each tspan, so that the properties that the paths inherit from
		// [Claude] them stay the same; a tspan without visible characters gets no group.
		SysXmlLinq.XElement textGroup = createGroup( textElement );
		textGroup.SetAttributeValue( "aria-label", fullText );
		Dictionary<SysXmlLinq.XElement, SysXmlLinq.XElement> groups = new() { [textElement] = textGroup };
		foreach( Run run in runs )
		{
			if( run.Commands.Count == 0 )
				continue;
			SysXmlLinq.XElement path = new( svgNamespace + "path", new SysXmlLinq.XAttribute( "d", formatPathData( run.Commands ) ) );
			getGroup( run.Element ).Add( path );
		}
		return textGroup;

		SysXmlLinq.XElement getGroup( SysXmlLinq.XElement element )
		{
			if( groups.TryGetValue( element, out SysXmlLinq.XElement? group ) )
				return group;
			group = createGroup( element );
			getGroup( element.Parent.OrThrow() ).Add( group );
			groups.Add( element, group );
			return group;
		}
	}

	// [Claude] Collects the characters of the element and its tspans, with the white space handling of SVG 1.1: with
	// [Claude] `xml:space="preserve"`, newlines and tabs become spaces; otherwise, newlines are removed, tabs become spaces,
	// [Claude] and leading and consecutive spaces are removed.
	static void collectCharacters( SysXmlLinq.XElement element, List<Character> characters, Dictionary<SysXmlLinq.XElement, (int Start, int End)> ranges, Sys.Action<string> addError )
	{
		int start = characters.Count;
		bool preserve = isSpacePreserved( element );
		foreach( SysXmlLinq.XNode node in element.Nodes() )
		{
			if( node is SysXmlLinq.XText textNode )
			{
				foreach( char rawCharacter in textNode.Value )
				{
					if( !preserve && rawCharacter is '\n' or '\r' )
						continue;
					char character = rawCharacter is '\n' or '\r' or '\t' ? ' ' : rawCharacter;
					if( !preserve && character == ' ' && (characters.Count == 0 || characters[^1].Value == ' ') )
						continue;
					characters.Add( new Character( character, element, !preserve ) );
				}
			}
			else if( node is SysXmlLinq.XElement child )
			{
				if( child.Name == tspanName )
					collectCharacters( child, characters, ranges, addError );
				else if( !ignoredChildNames.Contains( child.Name ) )
					addError( $"contains a '{child.Name.LocalName}' element, which is not supported" );
			}
		}
		ranges.Add( element, (start, characters.Count) );
	}

	static bool isSpacePreserved( SysXmlLinq.XElement element )
	{
		for( SysXmlLinq.XElement? current = element; current != null; current = current.Parent )
		{
			string? value = current.Attribute( SysXmlLinq.XNamespace.Xml + "space" )?.Value;
			if( value != null )
				return value == "preserve";
		}
		return false;
	}

	// [Claude] Returns the font in effect for the element, or reports an error and returns null if the font is not one of
	// [Claude] the fonts that the converter has.
	static Font? getFont( SysXmlLinq.XElement element, Sys.Action<string> addError )
	{
		string? fontFamily = Helpers.GetEffectiveProperty( element, "font-family" );
		string family = fontFamily?.Split( ',' )[0].Trim().Trim( '\'', '"' ) ?? "";
		string weightText = Helpers.GetEffectiveProperty( element, "font-weight" ) ?? "normal";
		string styleText = Helpers.GetEffectiveProperty( element, "font-style" ) ?? "normal";
		string? sizeText = Helpers.GetEffectiveProperty( element, "font-size" );
		int weight = weightText switch
		{
			"normal" => 400,
			"bold" => 700,
			_ => int.TryParse( weightText, SysGlob.NumberStyles.None, SysGlob.CultureInfo.InvariantCulture, out int number ) ? number : -1
		};
		if( weight == -1 )
		{
			addError( $"uses font-weight {weightText}, which is not supported" );
			return null;
		}
		if( styleText is not "normal" and not "italic" )
		{
			addError( $"uses font-style {styleText}, which is not supported" );
			return null;
		}
		if( sizeText == null )
		{
			addError( "has no font-size" );
			return null;
		}
		float? size = parseLength( sizeText, addError );
		if( size == null )
			return null;
		(string Family, int Weight, bool Italic) style = (family, weight, styleText == "italic");
		if( !fontFiles.TryGetValue( style, out FilePath? fontFilePath ) )
		{
			addError( $"uses font-family {fontFamily ?? "(none)"} with font-weight {weightText} and font-style {styleText}, for which there is no font file" );
			return null;
		}
		if( !fontFamiliesByStyle.TryGetValue( style, out FontFamily fontFamilyObject ) )
		{
			// [Claude] Load each file into a collection of its own, because files of different weights of the same family
			// [Claude] would otherwise be merged into one family, from which the right weight could not be selected.
			FontCollection collection = new();
			fontFamilyObject = collection.Add( fontFilePath.Path, SysGlob.CultureInfo.InvariantCulture );
			fontFamiliesByStyle.Add( style, fontFamilyObject );
		}
		return fontFamilyObject.CreateFont( size.Value, fontFamilyObject.GetAvailableStyles().Single() );
	}

	static Dictionary<(string Family, int Weight, bool Italic), FilePath> loadFontFiles()
	{
		Dictionary<(string Family, int Weight, bool Italic), FilePath> result = new();
		foreach( FilePath filePath in fontsDirectoryPath.EnumerateFiles( "*.ttf", recursive: false ) )
		{
			(string Family, int Weight, bool Italic) style = readFontStyle( filePath );
			if( !result.TryAdd( style, filePath ) )
				throw new MikeNakis.Kit.ApplicationException( $"The font files '{result[style]}' and '{filePath}' are both {style.Family} with weight {style.Weight}{(style.Italic ? " italic" : "")}" );
		}
		return result;
	}

	// [Claude] Reads the style that a TrueType font file declares.
	// [Claude] The family is the typographic family (name 16) when the file has one, because then the legacy family
	// [Claude] (name 1) includes the weight, as in "Bitter ExtraBold"; the weight is `usWeightClass` of the OS/2 table, and
	// [Claude] the italic flag is bit 0 of its `fsSelection`.
	static (string Family, int Weight, bool Italic) readFontStyle( FilePath filePath )
	{
		byte[] data = filePath.ReadAllBytes();
		int tableCount = readUInt16( 4 );
		int nameOffset = -1;
		int os2Offset = -1;
		for( int index = 0; index < tableCount; index++ )
		{
			int recordOffset = 12 + 16 * index;
			string tag = SysText.Encoding.ASCII.GetString( data, recordOffset, 4 );
			int tableOffset = (int)SysBuffers.BinaryPrimitives.ReadUInt32BigEndian( Sys.MemoryExtensions.AsSpan( data, recordOffset + 8 ) );
			if( tag == "name" )
				nameOffset = tableOffset;
			else if( tag == "OS/2" )
				os2Offset = tableOffset;
		}
		if( nameOffset == -1 || os2Offset == -1 )
			throw new MikeNakis.Kit.ApplicationException( $"The font file '{filePath}' lacks a 'name' or 'OS/2' table" );
		string? legacyFamily = null;
		string? typographicFamily = null;
		int recordCount = readUInt16( nameOffset + 2 );
		int stringsOffset = nameOffset + readUInt16( nameOffset + 4 );
		for( int index = 0; index < recordCount; index++ )
		{
			int recordOffset = nameOffset + 6 + 12 * index;
			// [Claude] Read only the names for Windows (platform 3), in Unicode (encoding 1), in US English (language 0x409),
			// [Claude] which every font from Google Fonts has.
			if( readUInt16( recordOffset ) != 3 || readUInt16( recordOffset + 2 ) != 1 || readUInt16( recordOffset + 4 ) != 0x409 )
				continue;
			int nameId = readUInt16( recordOffset + 6 );
			string value = SysText.Encoding.BigEndianUnicode.GetString( data, stringsOffset + readUInt16( recordOffset + 10 ), readUInt16( recordOffset + 8 ) );
			if( nameId == 1 )
				legacyFamily = value;
			else if( nameId == 16 )
				typographicFamily = value;
		}
		string family = typographicFamily ?? legacyFamily ?? throw new MikeNakis.Kit.ApplicationException( $"The font file '{filePath}' has no family name" );
		return (family, readUInt16( os2Offset + 4 ), (readUInt16( os2Offset + 62 ) & 1) != 0);

		int readUInt16( int offset ) => SysBuffers.BinaryPrimitives.ReadUInt16BigEndian( Sys.MemoryExtensions.AsSpan( data, offset ) );
	}

	static float[]? parseLengthList( string? text, Sys.Action<string> addError )
	{
		if( text == null )
			return null;
		string[] parts = text.Split( new[] { ' ', ',', '\t', '\n', '\r' }, Sys.StringSplitOptions.RemoveEmptyEntries );
		float[] values = new float[parts.Length];
		for( int index = 0; index < parts.Length; index++ )
		{
			float? value = parseLength( parts[index], addError );
			if( value == null )
				return null;
			values[index] = value.Value;
		}
		return values;
	}

	// [Claude] Parses a length in user units, which may be written with the unit `px`; any other unit is reported as an
	// [Claude] error, because it would need the viewport or the font to be converted to user units.
	static float? parseLength( string text, Sys.Action<string> addError )
	{
		string number = text.Trim();
		if( number.EndsWith( "px", Sys.StringComparison.Ordinal ) )
			number = number[..^2];
		if( float.TryParse( number, SysGlob.NumberStyles.Float, SysGlob.CultureInfo.InvariantCulture, out float value ) )
			return value;
		addError( $"uses the length '{text}', which is not supported" );
		return null;
	}

	// [Claude] Creates the group that replaces a text or tspan element, with all of its attributes and style properties
	// [Claude] except those that only affect the layout of text.
	static SysXmlLinq.XElement createGroup( SysXmlLinq.XElement element )
	{
		SysXmlLinq.XElement group = new( svgNamespace + "g" );
		foreach( SysXmlLinq.XAttribute attribute in element.Attributes() )
		{
			if( attribute.IsNamespaceDeclaration || positionAttributeNames.Contains( attribute.Name.LocalName ) && attribute.Name.Namespace == SysXmlLinq.XNamespace.None )
				continue;
			if( attribute.Name == SysXmlLinq.XNamespace.Xml + "space" || textPropertyNames.Contains( attribute.Name.LocalName ) && attribute.Name.Namespace == SysXmlLinq.XNamespace.None )
				continue;
			if( attribute.Name == "style" )
			{
				string style = string.Join( ";", attribute.Value.Split( ';' ).Where( declaration => declaration.Trim().Length > 0 && !textPropertyNames.Contains( declaration.Split( ':', 2 )[0].Trim() ) ) );
				if( style.Length > 0 )
					group.SetAttributeValue( "style", style );
				continue;
			}
			group.SetAttributeValue( attribute.Name, attribute.Value );
		}
		return group;
	}

	static string formatPathData( List<(char Verb, SysNumerics.Vector2[] Points)> commands )
	{
		SysText.StringBuilder builder = new();
		SysNumerics.Vector2 currentPoint = default;
		SysNumerics.Vector2 subpathStart = default;
		foreach( (char verb, SysNumerics.Vector2[] points) in commands )
		{
			// [Claude] Skip the lines to the current point, which the layout engine emits before each curve, and which
			// [Claude] would only make the file bigger.
			if( verb == 'L' && points[0] == currentPoint )
				continue;
			if( verb == 'M' )
				subpathStart = points[0];
			currentPoint = verb == 'Z' ? subpathStart : points[^1];
			if( builder.Length > 0 )
				builder.Append( ' ' );
			builder.Append( verb );
			foreach( SysNumerics.Vector2 point in points )
				builder.Append( ' ' ).Append( formatNumber( point.X ) ).Append( ' ' ).Append( formatNumber( point.Y ) );
		}
		return builder.ToString();

		static string formatNumber( float value )
		{
			string text = Sys.Math.Round( value, 3 ).ToString( "0.###", SysGlob.CultureInfo.InvariantCulture );
			return text == "-0" ? "0" : text;
		}
	}

	// [Claude] Records the outlines of the glyphs as path commands, in the coordinates of the text element.
	sealed class PathRecorder : IGlyphRenderer
	{
		public readonly List<(char Verb, SysNumerics.Vector2[] Points)> Commands = new();
		public bool MissingGlyph;

		public void BeginText( in FontRectangle bounds ) { }
		public void EndText() { }

		public bool BeginGlyph( in FontRectangle bounds, in GlyphRendererParameters parameters )
		{
			if( parameters.GlyphId == 0 )
				MissingGlyph = true;
			return true;
		}

		public void EndGlyph() { }
		public void BeginFigure() { }
		public void MoveTo( SysNumerics.Vector2 point ) => Commands.Add( ('M', new[] { point }) );
		public void LineTo( SysNumerics.Vector2 point ) => Commands.Add( ('L', new[] { point }) );
		public void QuadraticBezierTo( SysNumerics.Vector2 secondControlPoint, SysNumerics.Vector2 point ) => Commands.Add( ('Q', new[] { secondControlPoint, point }) );
		public void CubicBezierTo( SysNumerics.Vector2 secondControlPoint, SysNumerics.Vector2 thirdControlPoint, SysNumerics.Vector2 point ) => Commands.Add( ('C', new[] { secondControlPoint, thirdControlPoint, point }) );
		public void EndFigure() => Commands.Add( ('Z', Sys.Array.Empty<SysNumerics.Vector2>()) );
		public TextDecorations EnabledDecorations() => TextDecorations.None;
		public void SetDecoration( TextDecorations textDecorations, SysNumerics.Vector2 start, SysNumerics.Vector2 end, float thickness ) { }
	}
}
