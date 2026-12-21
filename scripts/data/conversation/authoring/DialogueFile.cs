using System;
using System.Collections.Generic;
using System.IO;

// One character while the dialogue tool has it open: its rows, its graph layout,
// and how both compare with what is on disk.
public sealed class DialogueFile
{
	public readonly string Path;
	public readonly string LayoutPath;
	public readonly string World;
	public readonly string Character;

	// Null when the file could not be read at all. Replaced only by a reload.
	public DialogueDocument Document { get; private set; }
	public readonly DialogueLayout Layout = new DialogueLayout();
	// What reading it reported.
	public DialogueProblemList ReadProblems { get; private set; } = new DialogueProblemList();

	readonly DiskCopy _disk;
	readonly DiskCopy _layoutDisk;
	// What a save would have written when it was last read or saved; null when there
	// is nothing on disk to match.
	string _savedText;
	string _savedLayout;

	public DialogueFile(string repoRoot, string world, string character)
	{
		World = world;
		Character = character;
		Path = DialoguePaths.Dialogue(repoRoot, world, character);
		LayoutPath = DialoguePaths.Layout(repoRoot, world, character);
		_disk = new DiskCopy(Path);
		_layoutDisk = new DiskCopy(LayoutPath);
	}

	// A file with a reading error is shown but not edited: part of it may not have
	// been understood, and saving would lose that part.
	public bool CanEdit => Document != null && ReadProblems.Errors == 0;

	public bool IsUnsaved { get; private set; }

	// Call after anything changes the rows or the layout.
	public void UpdateUnsaved()
	{
		IsUnsaved = CanEdit && (DialogueWriter.Write(Document) != _savedText || Layout.Write() != _savedLayout);
	}

	// A character that has no file yet.
	public void Start(DialogueDocument document)
	{
		Document = document;
		_savedLayout = Layout.Write();
		UpdateUnsaved();
	}

	// True when the document is the same object as before, so its undo history
	// still applies.
	public bool Read()
	{
		_disk.Take();
		_layoutDisk.Take();
		ReadProblems = new DialogueProblemList();
		DialogueDocument read = DialogueReader.Read(Path, World, ReadProblems);
		Layout.CopyFrom(DialogueLayout.Read(LayoutPath, ReadProblems));
		bool keep = Document != null && read != null;
		if (keep)
		{
			var rows = new List<DialogueRow>(read.Rows);
			read.SetRows(Array.Empty<DialogueRow>());
			Document.SetRows(rows);
			Document.ExtraColumns.Clear();
			Document.ExtraColumns.AddRange(read.ExtraColumns);
			Document.Source = read.Source;
		}
		else
		{
			Document = read;
		}
		_savedText = read != null ? DialogueWriter.Write(Document) : null;
		_savedLayout = Layout.Write();
		UpdateUnsaved();
		return keep;
	}

	// False, with an error reported, when either file cannot be written.
	public bool Save(DialogueProblemList problems)
	{
		if (!DialogueWriter.Save(Document, problems) || !Layout.Save(LayoutPath, problems))
		{
			return false;
		}
		_disk.Take();
		_layoutDisk.Take();
		_savedText = DialogueWriter.Write(Document);
		_savedLayout = Layout.Write();
		UpdateUnsaved();
		return true;
	}

	public bool IsOnDisk => File.Exists(Path);

	// Whether another program has written, or removed, either file since it was last
	// read or saved here.
	public bool HasChangedOnDisk()
	{
		return _disk.HasChanged() || _layoutDisk.HasChanged();
	}

	// Leaves what is on disk to be overwritten by the next save.
	public void KeepOverDisk()
	{
		_disk.Take();
		_layoutDisk.Take();
		_savedText = null;
		UpdateUnsaved();
	}

	// A file's bytes when last looked at.
	sealed class DiskCopy
	{
		readonly string _path;
		byte[] _bytes;
		DateTime _written;
		long _length;

		public DiskCopy(string path)
		{
			_path = path;
		}

		public void Take()
		{
			// Before the bytes, so that a write in between is seen as a change.
			(_written, _length) = Stamp();
			if (!TryRead(out _bytes))
			{
				// Matches no real file, so it is looked at again.
				_length = -2;
			}
		}

		public bool HasChanged()
		{
			(DateTime written, long length) = Stamp();
			if (written == _written && length == _length)
			{
				return false;
			}
			// A file another program holds is looked at again next time.
			if (!TryRead(out byte[] bytes))
			{
				return false;
			}
			if ((bytes == null) != (_bytes == null) || (bytes != null && !bytes.AsSpan().SequenceEqual(_bytes)))
			{
				return true;
			}
			(_written, _length) = (written, length);
			return false;
		}

		(DateTime Written, long Length) Stamp()
		{
			var info = new FileInfo(_path);
			return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, -1);
		}

		// `bytes` is null for a file that does not exist.
		bool TryRead(out byte[] bytes)
		{
			bytes = null;
			try
			{
				bytes = File.Exists(_path) ? DialogueTsv.ReadBytes(_path) : null;
				return true;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				return false;
			}
		}
	}
}
