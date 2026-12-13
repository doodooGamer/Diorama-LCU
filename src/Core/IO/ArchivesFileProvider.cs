using BrickVault;
using BrickVault.Types;
using Common;

namespace Diorama.Core.IO
{
    internal class ArchivesFileProvider : IFileProvider
    {
        private readonly string location;
        private readonly List<DATFile> Archives = new();
        private readonly Dictionary<string, DATFile> ArchivesByName = new();

        public ArchivesFileProvider(string path)
        {
            location = path;

            foreach (var archivePath in Directory.EnumerateFiles(location, "*.DAT*", SearchOption.AllDirectories))
            {
                DATFile datFile = DATFile.Open(archivePath);
                if (datFile != null)
                {
                    Archives.Add(datFile);
                    if (!ArchivesByName.TryAdd(datFile.FileName.ToLowerInvariant(), datFile))
                    {
                        throw new Exception($"Location contains two DAT archives with the same name: {datFile.FileName}");
                    }
                }
            }
        }

        public Common.RawFile GetFile(string path)
        {
            foreach (var archive in Archives)
            {
                var file = archive.FileTree.GetFile(path);
                if (file != null)
                {
                    Common.RawFile extract = new Common.RawFile(new MemoryStream());

                    // The current public BrickVault API accepts BrickVault.RawFile
                    // as its source stream and writes the extracted bytes to the
                    // destination stream. Keep those two RawFile classes explicit.
                    using (var datSource = new BrickVault.RawFile(archive.FileLocation))
                    {
                        archive.ExtractFile(file, datSource, extract.fileStream);
                    }

                    extract.SetFileLocation(new ArchiveFileLocation(archive.FileLocation, file.Path));
                    extract.Seek(0, SeekOrigin.Begin);
                    return extract;
                }
            }

            return null!;
        }

        private bool HasExtension(ArchiveFile archiveFile, params string[] extensions)
        {
            return extensions.Length == 0 || extensions.Any(ext =>
                archiveFile.Path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        }

        public IEnumerable<Common.RawFile> EnumerateFiles(params string[] extensions)
        {
            foreach (var archive in Archives)
            {
                // Reuse one source DAT stream for this archive. ExtractFile seeks
                // to the requested file offset before each extraction.
                using (var datSource = new BrickVault.RawFile(archive.FileLocation))
                {
                    foreach (var archiveFile in archive.Files)
                    {
                        if (!HasExtension(archiveFile, extensions))
                            continue;

                        using var file = new Common.RawFile(new MemoryStream());
                        file.SetFileLocation(new ArchiveFileLocation(archive.FileLocation, archiveFile.Path));

                        archive.ExtractFile(archiveFile, datSource, file.fileStream);
                        file.Seek(0, SeekOrigin.Begin);
                        yield return file;
                    }
                }
            }
        }

        public IEnumerable<FileLocation> EnumerateLocations(params string[] extensions)
        {
            foreach (var archive in Archives)
            {
                foreach (var archiveFile in archive.Files)
                {
                    if (HasExtension(archiveFile, extensions))
                    {
                        yield return new ArchiveFileLocation(archive.FileLocation, archiveFile.Path);
                    }
                }
            }
        }

        public Common.RawFile GetFileFromArchive(string archiveName, string location)
        {
            archiveName = archiveName.ToLowerInvariant();

            if (!ArchivesByName.TryGetValue(archiveName, out var archive))
                return GetFile(location);

            var file = archive.FileTree.GetFile(location);
            if (file != null)
            {
                Common.RawFile extract = new Common.RawFile(new MemoryStream());

                using (var datSource = new BrickVault.RawFile(archive.FileLocation))
                {
                    archive.ExtractFile(file, datSource, extract.fileStream);
                }

                extract.Seek(0, SeekOrigin.Begin);
                extract.SetFileLocation(new ArchiveFileLocation(archive.FileLocation, file.Path));
                return extract;
            }

            return GetFile(location); // try the other archives
        }
    }
}
