using CMI.Access.Repository.Systems.Rosetta;
using CMI.Contract.Common;
using CMI.Contract.Messaging;
using CMI.Contract.Repository;
using CMI.Manager.Repository.Properties;
using MassTransit;
using Serilog;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Diagnostics;
using CMI.Engine.PackageMetadata.Systems.Rosetta.Schema;
using System.IO.Compression;
using System.IO;
using System.Linq;
using File = System.IO.File;

namespace CMI.Manager.Repository.Systems.Rosetta
{
    public class RosettaRepositoryProvider : IRepositoryProvider
    {
        private readonly IRosettaDataAccess rosettaDataAccess;
        private readonly IRequestClient<FindArchiveRecordRequest> indexClient;
        private readonly IBus bus;
        private readonly IPackageHandler handler;

        public RosettaRepositoryProvider(IRosettaDataAccess rosettaDataAccess, IPackageHandler handler, IRequestClient<FindArchiveRecordRequest> indexClient, IBus bus)
        {
            this.handler = handler;
            this.rosettaDataAccess = rosettaDataAccess;       
            this.indexClient = indexClient;                              
            this.bus = bus;
        }

        public List<RepositoryPackage> PrimaryData { get; set; }

        /// <summary>
        /// We already have the package. Here the order is updated, the name comes because the interface is used on several repositories.
        /// </summary>
        /// <param name="packageId"></param>
        /// <param name="archiveRecordId"></param>
        /// <param name="createMetadataXml"></param>
        /// <param name="fileTypesToIgnore"></param>
        /// <param name="primaerdatenAuftragId"></param>
        /// <returns></returns>
        public async Task<RepositoryPackageResult> GetPackage(string packageId, string archiveRecordId, bool createMetadataXml, List<string> fileTypesToIgnore, int primaerdatenAuftragId)
        {
            Log.Information("RosettaRepositoryProvider GetPackage {packageId} for archiveRecord {archiveRecordId}", packageId, archiveRecordId);
            var currentStatus = AufbereitungsStatusEnum.AuftragGestartet;
            await UpdatePrimaerdatenAuftragStatus(primaerdatenAuftragId, currentStatus);
            var watch = new Stopwatch();
            watch.Start();
            var repositoryPackageResult = new RepositoryPackageResult
            {
                Success = false,
                Valid = false
            };
            
            var success = await rosettaDataAccess.ExportIntellectualEntity(Settings.Default.TempStoragePath, packageId);
            var zipFileName = Path.GetRandomFileName();
            if (success)
            {
                currentStatus = AufbereitungsStatusEnum.PrimaerdatenExtrahiert;
                await UpdatePrimaerdatenAuftragStatus(primaerdatenAuftragId, currentStatus);
                var archiveRecord = indexClient.GetResponse<FindArchiveRecordResponse>(new FindArchiveRecordRequest { ArchiveRecordId = archiveRecordId }).Result.Message.ElasticArchiveRecord;
               
                var metsXml = File.ReadAllText(Path.Combine(Settings.Default.TempStoragePath, packageId, "ie.xml"));
                var repositoryPackage = await BuildRepositoryPackageAsync(archiveRecord, metsXml, zipFileName);
                // ToDo: fileTypesToIgnore
                if (createMetadataXml)
                {
                    await handler.CreateMetadataXml(Settings.Default.TempStoragePath, repositoryPackage, new List<RepositoryFile>());
                }
                watch.Stop();
                repositoryPackage.RepositoryExtractionDuration = watch.ElapsedMilliseconds;
                repositoryPackageResult.Success = true;
                repositoryPackageResult.PackageDetails = repositoryPackage;
                repositoryPackageResult.Valid = true;

                BuildZipFile(archiveRecordId, packageId, zipFileName);
                currentStatus = AufbereitungsStatusEnum.ZipDateiErzeugt;
                await UpdatePrimaerdatenAuftragStatus(primaerdatenAuftragId, currentStatus);
            }

            // Make sure that the temporary folder is deleted
            DeleteTemporaryDirectory(Path.Combine(Settings.Default.TempStoragePath, packageId));
            DeleteTemporaryDirectory(Path.Combine(Settings.Default.TempStoragePath, zipFileName));

            return repositoryPackageResult;
        }

        public async Task<RepositoryPackageInfoResult> ReadPackageMetadata(ElasticArchiveRecord elasticArchiveRecord)
        {
            Log.Information("Read Package Metadata {PrimaryDataLink} for archiveRecord {archiveRecordId}", elasticArchiveRecord.PrimaryDataLink, elasticArchiveRecord.ArchiveRecordId);
            var metsXml = await rosettaDataAccess.GetIntellectualEntityMets(elasticArchiveRecord.PrimaryDataLink);
            if (!string.IsNullOrEmpty(metsXml))
            {
                // Zip file name not important here, because we are not creating a zip file
                var package = await BuildRepositoryPackageAsync(elasticArchiveRecord, metsXml, string.Empty);

                return new RepositoryPackageInfoResult
                {
                    Success = true,
                    PackageDetails = package,
                    Valid = true
                };
            }

            return new RepositoryPackageInfoResult
            {
                Success = false,
                Valid = false
            };
            
        }
        
        public async Task<RepositoryPackage> BuildRepositoryPackageAsync(ElasticArchiveRecord archiveRecord, string metsXml, string zipFileName)
        {
            var files = new List<RepositoryFile>();
            var rootFolder = new List<RepositoryFolder>();

            var mets = Mets.Deserialize(metsXml);

            var totalFileSize = 0L;
            if (mets.FileSec?.FileGrp != null)
            {
                // SIZE and MIMETYPE are not set on the file elements, they are in the technical metadata (amdSec)
                var characteristics = mets.GetGeneralFileCharacteristics();
                foreach (var file in GetFiles(mets.FileSec.FileGrp.Cast<object>()))
                {
                    var fileCharacteristics = file.ADMID?.Split(' ')
                        .Where(characteristics.ContainsKey)
                        .Select(id => characteristics[id])
                        .FirstOrDefault();

                    var size = file.SIZE;
                    if (fileCharacteristics != null && fileCharacteristics.TryGetValue(SectionGeneralFileCharacteristics.FileSizeBytes, out var sizeValue)
                        && long.TryParse(sizeValue, out var parsedSize))
                    {
                        size = parsedSize;
                    }

                    var mimeType = file.MIMETYPE;
                    if (fileCharacteristics != null && fileCharacteristics.TryGetValue(SectionGeneralFileCharacteristics.FileMIMEType, out var mimeValue))
                    {
                        mimeType = mimeValue;
                    }

                    string originalName = null;
                    fileCharacteristics?.TryGetValue(SectionGeneralFileCharacteristics.FileOriginalName, out originalName);

                    totalFileSize += size;
                    var name = Path.GetFileName(file.FLocat?.FirstOrDefault()?.Href ?? file.ID);
                    files.Add(new RepositoryFile
                    {
                        PhysicalName = name,
                        SipOriginalName = originalName,
                        Exported = true,
                        MimeType = mimeType,
                        Id = file.ID
                    });
                }
            }

            var preZip = DateTime.Now;
            var result = new RepositoryPackage
            {
                PackageFileName = zipFileName + ".zip",
                PackageId = archiveRecord.PrimaryDataLink,
                ArchiveRecordId = archiveRecord.ArchiveRecordId,
                SizeInBytes = totalFileSize,
                FileCount = files.Count,
                RepositoryExtractionDuration = DateTime.Now.Ticks - preZip.Ticks,
                FulltextExtractionDuration = 0,
                Files = files,
                Folders = rootFolder
            };

            return await Task.FromResult(result);
        }

        private static IEnumerable<FileType> GetFiles(IEnumerable<object> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case FileType file:
                        yield return file;
                        break;
                    case FileGrpType grp:
                        foreach (var child in GetFiles(grp.Items))
                        {
                            yield return child;
                        }
                        break;
                }
            }
        }


        private void BuildZipFile(string archiveRecordId, string primaryDataLink, string zipFilename)
        {
            var fileUrl = $@"{Path.Combine(Settings.Default.TempStoragePath, primaryDataLink)}\ie.xml";
            var entityPath = Path.GetDirectoryName(fileUrl);
            var targetFile = Path.Combine(Settings.Default.FileCopyDestinationPath, zipFilename + ".zip");
            var zipBaseDir = Path.Combine(Settings.Default.TempStoragePath, zipFilename);

            var contentDir = Path.Combine(zipBaseDir, "content");
            var headerDir = Path.Combine(zipBaseDir, "header");
            Directory.CreateDirectory(headerDir);

            // All representations (e.g. modified and preservation master) are listed in the METS, so all of them must be in the zip.
            // File names are prefixed with the unique file id, so they can share the content folder.
            foreach (var representationDir in Directory.GetDirectories(entityPath))
            {
                RosettaDataAccess.CopyDirectory(representationDir, contentDir);
            }

            if (File.Exists(targetFile))
            {
                File.Delete(targetFile);
            }

            ZipFile.CreateFromDirectory(zipBaseDir, targetFile);
            Log.Information("Created zip file {0}. ArchiveRecord Id: {1}", targetFile, archiveRecordId);
            Directory.Delete(Path.Combine(Settings.Default.TempStoragePath, primaryDataLink), true);
            Directory.Delete(zipBaseDir, true);
        }
        
        private async Task UpdatePrimaerdatenAuftragStatus(int primaerdatenAuftragId, AufbereitungsStatusEnum status, string errorText = null)
        {
            if (primaerdatenAuftragId > 0)
            {
                Log.Information("Auftrag mit Id {PrimaerdatenAuftragId} wurde im Repository-Service auf Status {Status} gesetzt.",
                    primaerdatenAuftragId, status.ToString());

                var ep = await bus.GetSendEndpoint(new Uri(bus.Address, BusConstants.AssetManagerUpdatePrimaerdatenAuftragStatusMessageQueue));
                await ep.Send<IUpdatePrimaerdatenAuftragStatus>(new UpdatePrimaerdatenAuftragStatus
                {
                    PrimaerdatenAuftragId = primaerdatenAuftragId,
                    Service = AufbereitungsServices.RepositoryService,
                    Status = status,
                    ErrorText = errorText
                });
            }
        }

        private static void DeleteTemporaryDirectory(string tempDir)
        {
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, true);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Unexpected error while deleting directory {tempDir}", tempDir);
                }
            }
        }

    }
}
