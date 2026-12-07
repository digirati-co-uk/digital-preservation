using System.Text.Json;
using System.Xml.Linq;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Mets;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Storage.Repository.Common.Mets;
using DigitalPreservation.Mets.StorageImpl;

namespace XmlGen.Tests;

public class MetsManagerTests
{
    private readonly MetsManager metsManager;
    private readonly MetsParser parser;
    private readonly MetsFromArchivalGroup metsFromArchivalGroup;

    public MetsManagerTests()
    {
        var serviceProvider = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();

        var factory = serviceProvider.GetService<ILoggerFactory>();
        var parserLogger = factory!.CreateLogger<MetsParser>();

        var metsLoader = new FileSystemMetsLoader();
        parser = new MetsParser(metsLoader, parserLogger);
        var metsStorage = new FileSystemMetsStorage(parser);
        var premisManager = new PremisManager();
        var premisManagerExif = new PremisManagerExif();
        var premisEventManager = new PremisEventManagerVirus();
        var metadataManager = new MetadataManager(premisManager, premisManagerExif, premisEventManager);
        metsManager = new MetsManager(parser, metsStorage, metadataManager);
        metsFromArchivalGroup = new MetsFromArchivalGroup(metsManager, parser, metadataManager);
    }

    [Fact]
    public async Task Can_Create_Empty_Mets()
    {
        var emptyMetsFi = new FileInfo("Outputs/empty-mets.xml");
        var result = await metsManager.CreateStandardMets(new Uri(emptyMetsFi.FullName), "Empty Mets File");

        result.Success.Should().BeTrue();
        result.Value.Should().NotBeNull();

        result.Value!.PhysicalStructure!.Directories.Should().HaveCount(2);
        result.Value.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Objects);
        result.Value.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Metadata);
        
        result.Value.PhysicalStructure.Files.Should().HaveCount(1);
        result.Value.PhysicalStructure.Files.Should().Contain(wd => wd.Name == "empty-mets.xml");
    }
    
    [Fact]
    public async Task Creating_Mets_From_An_AG_With_A_Preserved_Metadata_Folder_Reuses_The_Template_Divs()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-with-metadata.xml");
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken))!;

        // Give the AG a preserved metadata/ folder with content. The template METS already
        // contains divs and amdSecs for metadata/ (and metadata/ad-hoc/), so building must
        // REUSE them - a duplicate metadata div/amdSec was a real production AG-export bug.
        var metadataContainer = new Container
        {
            Id = new Uri($"{archivalGroup.Id}/metadata"),
            Name = FolderNames.Metadata
        };
        metadataContainer.Binaries.Add(new Binary
        {
            Id = new Uri($"{archivalGroup.Id}/metadata/report.txt"),
            Name = "report.txt",
            ContentType = "text/plain",
            Digest = "eb634d64ce8e6be5195174ceaef9ac9e19c37119f3b31618630aa633ccdbf68f",
            Size = 123
        });
        archivalGroup.Containers.Add(metadataContainer);

        // In DEBUG builds CreateStandardMets also asserts full navigability, which a
        // duplicate path would fail; the explicit assertions below hold in Release too.
        var result = await metsFromArchivalGroup.CreateStandardMets(
            new Uri(agMetsFi.FullName), archivalGroup, "ArchivalGroup Mets With Metadata");

        result.Success.Should().BeTrue(result.ErrorMessage ?? "");
        var xml = XDocument.Load(agMetsFi.FullName);
        XNamespace mets = "http://www.loc.gov/METS/";
        var amdSecIds = xml.Descendants(mets + "amdSec")
            .Select(a => (string)a.Attribute("ID")!).ToList();
        amdSecIds.Should().OnlyHaveUniqueItems();
        var physical = xml.Descendants(mets + "structMap")
            .Single(sm => (string?)sm.Attribute("TYPE") == "PHYSICAL");
        physical.Descendants(mets + "div")
            .Count(d => (string?)d.Attribute("ID") == Constants.MetadataDivId).Should().Be(1);
        xml.Descendants(mets + "file")
            .Count(f => (string?)f.Attribute("ID") == MetsIds.File("metadata/report.txt")).Should().Be(1);
    }

    [Fact]
    public async Task Can_Create_Mets_From_Archival_Group()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets.xml");
        
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(
            new Uri(agMetsFi.FullName), 
            archivalGroup!, 
            "ArchivalGroup Mets File");

        result.Success.Should().BeTrue();
        result.Value.Should().NotBeNull();

        result.Value!.PhysicalStructure!.Directories.Should().HaveCount(2);
        result.Value.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Objects);
        result.Value.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Metadata);
        
        result.Value.PhysicalStructure.Files.Should().HaveCount(1);
        result.Value.PhysicalStructure.Files.Should().Contain(wd => wd.Name == "archivalGroup-mets.xml");

        var objectsDir = result.Value.PhysicalStructure.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Files.Should().HaveCount(2);
        objectsDir.Directories.Should().HaveCount(1);
        
        objectsDir.Files[0].Name.Should().Be("Minutes LAQM 21 June 2020.pdf");
        objectsDir.Files[0].LocalPath.Should().Be("objects/minutes-laqm-21-june-2020.pdf");
        objectsDir.Files[0].Digest.Should().Be("eb634d64ce8e6be5195174ceaef9ac9e19c37119f3b31618630aa633ccdbf68f");
        objectsDir.Files[1].Name.Should().Be("MINUTES LAQM 8 Sept 2020.pdf");
        objectsDir.Files[1].LocalPath.Should().Be("objects/minutes-laqm-8-sept-2020.pdf");
        objectsDir.Files[1].Digest.Should().Be("9c5aa04a39812c80bcc824e366044c16fb090efb076c8552ca9ca932f0dfc981");
        
        var folderB = objectsDir.Directories[0];
        folderB.Name.Should().Be("folder b");
        folderB.LocalPath.Should().Be("objects/folder-b");
        folderB.Files.Should().HaveCount(0);
        folderB.Directories.Should().HaveCount(1);
        
        var folderBB = folderB.Directories[0];
        folderBB.Name.Should().Be("folder bb");
        folderBB.LocalPath.Should().Be("objects/folder-b/folder-bb");
        folderBB.Files.Should().HaveCount(1);
        folderBB.Directories.Should().HaveCount(0);

        var fileBB1 = folderBB.Files[0];
        fileBB1.Name.Should().Be("MINUTES LAQM 22 April 2020.pdf");
        fileBB1.LocalPath.Should().Be("objects/folder-b/folder-bb/minutes-laqm-22-april-2020.pdf");
        fileBB1.Digest.Should().Be("310fa7a479e0d0f79caf21e6a2c607e81bb0ccd5c2829bff7b816a49925419e7");
    }


    [Fact]
    public async Task Can_Add_Directories_To_Empty_Mets()
    {
        var emptyMetsFi = new FileInfo("Outputs/empty-mets-add-dirs.xml");
        var metsUri = new Uri(emptyMetsFi.FullName);
        var result = await metsManager.CreateStandardMets(
            metsUri, "Empty Mets File - Add Directories");
        
        result.Success.Should().BeTrue();
        var metsWrapper = result.Value!;
        metsWrapper.PhysicalStructure!.Directories.Should().HaveCount(2);
        metsWrapper.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Objects);
        metsWrapper.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Metadata);
        
        var dir = new WorkingDirectory
        {
            LocalPath = "objects/child-dir",
            Name = "Child Directory",
            Modified = DateTime.UtcNow
        };
        var addResult = await metsManager.HandleCreateFolder(metsUri, dir, metsWrapper.ETag!);
        addResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(metsUri);
        parseResult.Success.Should().BeTrue();

        var updatedWrapper = parseResult.Value!;
        // expect metadata and objects dirs, so Directories[1]
        updatedWrapper.PhysicalStructure!.Directories[1].Directories.Should().HaveCount(1);
        updatedWrapper.PhysicalStructure.Directories[1].Directories[0].Name.Should().Be("Child Directory");
        updatedWrapper.PhysicalStructure.Directories[1].Directories[0].LocalPath.Should().Be("objects/child-dir");
    }
    
    [Fact]
    public async Task Can_Add_Directories_To_ArchivalGroup_Mets()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-add-dirs.xml");
        var agMetsUri = new Uri(agMetsFi.FullName);
        
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(agMetsUri, archivalGroup!, 
            "ArchivalGroup Mets File - add folders");
        
        result.Success.Should().BeTrue();
        var metsWrapper = result.Value!;
        
        var dir = new WorkingDirectory
        {
            LocalPath = "objects/child-dir",
            Name = "Child Directory",
            Modified = DateTime.UtcNow
        };
        var addResult = await metsManager.HandleCreateFolder(agMetsUri, dir, metsWrapper.ETag!);
        addResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult.Success.Should().BeTrue();

        var updatedWrapper = parseResult.Value!;
        var objectsDir = updatedWrapper.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(2);
        objectsDir.Files.Should().HaveCount(2); // no changes here yet
        
        objectsDir.Files[0].Name.Should().Be("Minutes LAQM 21 June 2020.pdf");
        objectsDir.Files[0].LocalPath.Should().Be("objects/minutes-laqm-21-june-2020.pdf");
        objectsDir.Files[0].Digest.Should().Be("eb634d64ce8e6be5195174ceaef9ac9e19c37119f3b31618630aa633ccdbf68f");
        objectsDir.Files[1].Name.Should().Be("MINUTES LAQM 8 Sept 2020.pdf");
        objectsDir.Files[1].LocalPath.Should().Be("objects/minutes-laqm-8-sept-2020.pdf");
        objectsDir.Files[1].Digest.Should().Be("9c5aa04a39812c80bcc824e366044c16fb090efb076c8552ca9ca932f0dfc981");
        
        // But we do have one new directory
        // We expect case-insensitive alphabetical order
        objectsDir.Directories[0].Name.Should().Be("Child Directory");
        objectsDir.Directories[0].LocalPath.Should().Be("objects/child-dir");
        var folderB = objectsDir.Directories[1]; // now in second position
        folderB.Name.Should().Be("folder b");
        folderB.LocalPath.Should().Be("objects/folder-b");
        folderB.Files.Should().HaveCount(0);
        folderB.Directories.Should().HaveCount(1);
        
        // And this should be the same
        var folderBB = folderB.Directories[0];
        folderBB.Name.Should().Be("folder bb");
        folderBB.LocalPath.Should().Be("objects/folder-b/folder-bb");
        folderBB.Files.Should().HaveCount(1);
        folderBB.Directories.Should().HaveCount(0);
        var fileBB1 = folderBB.Files[0];
        fileBB1.Name.Should().Be("MINUTES LAQM 22 April 2020.pdf");
        fileBB1.LocalPath.Should().Be("objects/folder-b/folder-bb/minutes-laqm-22-april-2020.pdf");
        fileBB1.Digest.Should().Be("310fa7a479e0d0f79caf21e6a2c607e81bb0ccd5c2829bff7b816a49925419e7");
        
        // Now let's make some further folder changes
        var dir2 = new WorkingDirectory
        {
            LocalPath = "objects/folder-b/z-child-of-b",
            Name = "Z Child of Directory B",
            Modified = DateTime.UtcNow
        };
        var addResult2 = await metsManager.HandleCreateFolder(agMetsUri, dir2, updatedWrapper.ETag!);
        addResult2.Success.Should().BeTrue();
        
        var parseResult2 = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult2.Success.Should().BeTrue();
        
        var updatedWrapper2 = parseResult2.Value!;
        objectsDir = updatedWrapper2.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        folderB = objectsDir.Directories[1]; // now in second position
        folderB.Name.Should().Be("folder b");
        folderB.Directories.Should().HaveCount(2); 
        folderB.Directories[0].Name.Should().Be("folder bb");
        folderB.Directories[0].LocalPath.Should().Be("objects/folder-b/folder-bb");
        folderB.Directories[1].Name.Should().Be("Z Child of Directory B");
        folderB.Directories[1].LocalPath.Should().Be("objects/folder-b/z-child-of-b");
        
        // And another folder
        var dir3 = new WorkingDirectory
        {
            LocalPath = "objects/folder-b/folder-bb/child-of-bb",
            Name = "Child of Directory BB",
            Modified = DateTime.UtcNow
        };
        var addResult3 = await metsManager.HandleCreateFolder(agMetsUri, dir3, updatedWrapper2.ETag!);
        addResult3.Success.Should().BeTrue();
        
        var parseResult3 = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult3.Success.Should().BeTrue();
        
        var updatedWrapper3 = parseResult3.Value!;
        objectsDir = updatedWrapper3.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        folderB = objectsDir.Directories[1]; // still in second position
        folderB.Name.Should().Be("folder b");
        folderB.Directories.Should().HaveCount(2); 
        folderBB = folderB.Directories[0];
        folderBB.Name.Should().Be("folder bb");
        folderBB.LocalPath.Should().Be("objects/folder-b/folder-bb");
        folderB.Directories[1].Name.Should().Be("Z Child of Directory B");
        folderB.Directories[1].LocalPath.Should().Be("objects/folder-b/z-child-of-b");

        // Now a child dir
        folderBB.Directories.Should().HaveCount(1);
        folderBB.Directories[0].Name.Should().Be("Child of Directory BB");
        folderBB.Directories[0].LocalPath.Should().Be("objects/folder-b/folder-bb/child-of-bb");
    }
    
    [Fact]
    public async Task Can_Add_Files_To_Empty_Mets()
    {
        var emptyMetsFi = new FileInfo("Outputs/empty-mets-add-files.xml");
        var metsUri = new Uri(emptyMetsFi.FullName);
        var result = await metsManager.CreateStandardMets(
            metsUri, "Empty Mets File - Add Files");
        
        result.Success.Should().BeTrue();
        var metsWrapper = result.Value!;
        metsWrapper.PhysicalStructure!.Directories.Should().HaveCount(2);
        metsWrapper.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Objects);
        metsWrapper.PhysicalStructure.Directories.Should().Contain(wd => wd.Name == FolderNames.Metadata);
        
        var file = new WorkingFile
        {
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            LocalPath = "objects/readme.txt",
            Size = 9999,
            Name = "readme.txt",
            Modified = DateTime.UtcNow
        };
        var addResult = await metsManager.HandleSingleFileUpload(metsUri, file, metsWrapper.ETag!);
        addResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(metsUri);
        parseResult.Success.Should().BeTrue();

        var updatedWrapper = parseResult.Value!;
        var objectsDir = updatedWrapper.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(0);
        objectsDir.Files.Should().HaveCount(1);
        objectsDir.Files[0].Name.Should().Be("readme.txt");
        objectsDir.Files[0].LocalPath.Should().Be("objects/readme.txt");
        objectsDir.Files[0].Size.Should().Be(9999);
        objectsDir.Files[0].ContentType.Should().Be("text/plain");
        objectsDir.Files[0].Digest.Should().Be("801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105");
    }
    
    [Fact]
    public async Task Can_Add_Files_To_ArchivalGroup_Mets()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-add-files.xml");
        var agMetsUri = new Uri(agMetsFi.FullName);
        
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(agMetsUri, archivalGroup!, 
            "ArchivalGroup Mets File - add folders");
        
        result.Success.Should().BeTrue();
        var metsWrapper = result.Value!;
        
        var file = new WorkingFile
        {
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            LocalPath = "objects/readme.txt",
            Size = 9999,
            Name = "readme.txt",
            Modified = DateTime.UtcNow
        };
        var addResult = await metsManager.HandleSingleFileUpload(agMetsUri, file, metsWrapper.ETag!);
        addResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult.Success.Should().BeTrue();

        var updatedWrapper = parseResult.Value!;
        var objectsDir = updatedWrapper.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(1);
        objectsDir.Files.Should().HaveCount(3); // an extra file, should be last because "r"
        objectsDir.Files[2].Name.Should().Be("readme.txt");
        objectsDir.Files[2].LocalPath.Should().Be("objects/readme.txt");
        objectsDir.Files[2].Size.Should().Be(9999);
        objectsDir.Files[2].ContentType.Should().Be("text/plain");
        objectsDir.Files[2].Digest.Should().Be("801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105");

        var file2 = new WorkingFile
        {
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            LocalPath = "objects/folder-b/folder-bb/readme.txt",
            Name = "README",
            Modified = DateTime.UtcNow
        };
        var addResult2 = await metsManager.HandleSingleFileUpload(agMetsUri, file2, updatedWrapper.ETag!);
        addResult2.Success.Should().BeTrue();
        
        var parseResult2 = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult2.Success.Should().BeTrue();

        var updatedWrapper2 = parseResult2.Value!;
        objectsDir = updatedWrapper2.PhysicalStructure!.Directories.Single(d =>  d.Name == FolderNames.Objects);
        var folderBB = objectsDir.Directories[0].Directories[0];
        folderBB.Files.Should().HaveCount(2);
        folderBB.Files[1].Name.Should().Be("README");
        folderBB.Files[1].LocalPath.Should().Be("objects/folder-b/folder-bb/readme.txt");
        folderBB.Files[1].ContentType.Should().Be("text/plain");
        folderBB.Files[1].Digest.Should().Be("801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105");
    }
    
    
    [Fact]
    public async Task Can_Delete_Files_From_Mets()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-delete-files.xml");
        var agMetsUri = new Uri(agMetsFi.FullName);
        
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(agMetsUri, archivalGroup!, "ArchivalGroup Mets File Deletion");

        result.Success.Should().BeTrue();
        result.Value.Should().NotBeNull();

        var fileToDelete = "objects/minutes-laqm-21-june-2020.pdf";
        var deleteResult = await metsManager.HandleDeleteObject(agMetsUri, fileToDelete, result.Value!.ETag!);
        deleteResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult.Success.Should().BeTrue();
        
        var updatedWrapper = parseResult.Value!;
        var objectsDir = updatedWrapper.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(1);
        objectsDir.Files.Should().HaveCount(1); // ONE LESS FILE
        objectsDir.Files[0].LocalPath.Should().Be("objects/minutes-laqm-8-sept-2020.pdf");
    }
    
    [Fact]
    public async Task Can_Delete_Directories_From_Mets()
    {
        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-delete-dirs.xml");
        var agMetsUri = new Uri(agMetsFi.FullName);
        
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(agMetsUri, archivalGroup!, "ArchivalGroup Mets Directory Deletion");

        result.Success.Should().BeTrue();
        result.Value.Should().NotBeNull();
        
        // Try to delete the folder straight away:
        var folderToDelete = "objects/folder-b/folder-bb";
        var deleteFolderResult = await metsManager.HandleDeleteObject(agMetsUri, folderToDelete, result.Value!.ETag!);
        deleteFolderResult.Success.Should().BeFalse();
        deleteFolderResult.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        deleteFolderResult.ErrorMessage.Should().Be("Cannot delete a non-empty directory.");

        // Can't do that! need to delete its contents first
        var fileToDelete = "objects/folder-b/folder-bb/minutes-laqm-22-april-2020.pdf";
        var deleteFileResult = await metsManager.HandleDeleteObject(agMetsUri, fileToDelete, result.Value.ETag!);
        deleteFileResult.Success.Should().BeTrue();
        
        var parseResult = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult.Success.Should().BeTrue();
        
        var updatedWrapper = parseResult.Value!;
        var objectsDir = updatedWrapper.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(1);
        objectsDir.Directories[0].Directories[0].Files.Should().HaveCount(0);
        
        // Now try to delete the folder again
        var deleteFolderResult2 = await metsManager.HandleDeleteObject(agMetsUri, folderToDelete, parseResult.Value!.ETag!);
        deleteFolderResult2.Success.Should().BeTrue();
        
        var parseResult2 = await parser.GetMetsFileWrapper(agMetsUri);
        parseResult2.Success.Should().BeTrue();
        var updatedWrapper2 = parseResult2.Value!;
        
        objectsDir = updatedWrapper2.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        objectsDir.Directories.Should().HaveCount(1);
        objectsDir.Directories[0].Directories.Should().HaveCount(0);
    }

    [Fact]
    public async Task Stale_ETag_Returns_PreconditionFailed()
    {
        // If a deposit's METS has been modified since the caller last read it,
        // the ETag will no longer match. HandleSingleFileUpload must return
        // PreconditionFailed rather than silently overwriting the intervening changes.

        var metsFi = new FileInfo("Outputs/etag-mismatch.xml");
        var metsUri = new Uri(metsFi.FullName);
        var createResult = await metsManager.CreateStandardMets(metsUri, "ETag Test");
        createResult.Success.Should().BeTrue();

        var file = new WorkingFile
        {
            LocalPath = "objects/readme.txt",
            Name = "readme.txt",
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            Size = 100,
            Modified = DateTime.UtcNow
        };

        var result = await metsManager.HandleSingleFileUpload(metsUri, file, "not-the-real-etag");

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.PreconditionFailed);
    }

    [Fact]
    public async Task Delete_Non_Existent_Path_Returns_NotFound()
    {
        // Attempting to delete a file or directory that is not present in the METS
        // must return NotFound, not throw or silently succeed.

        var agFi = new FileInfo("Samples/archivalGroup.json");
        var agMetsFi = new FileInfo("Outputs/archivalGroup-mets-delete-notfound.xml");
        var agMetsUri = new Uri(agMetsFi.FullName);
        var archivalGroup = JsonSerializer.Deserialize<ArchivalGroup>(await File.ReadAllTextAsync(agFi.FullName, TestContext.Current.CancellationToken));
        var result = await metsFromArchivalGroup.CreateStandardMets(agMetsUri, archivalGroup!, "Delete NotFound Test");
        result.Success.Should().BeTrue();

        var deleteResult = await metsManager.HandleDeleteObject(
            agMetsUri, "objects/does-not-exist.pdf", result.Value!.ETag!);

        deleteResult.Success.Should().BeFalse();
        deleteResult.ErrorCode.Should().Be(ErrorCodes.NotFound);
    }

    [Fact]
    public async Task Upload_To_Missing_Parent_Directory_Returns_BadRequest()
    {
        // If a caller tries to upload a file to a path whose parent directory
        // has not yet been added to METS, MetsManager must return BadRequest.
        // The caller is required to call HandleCreateFolder first.

        var metsFi = new FileInfo("Outputs/missing-parent.xml");
        var metsUri = new Uri(metsFi.FullName);
        var createResult = await metsManager.CreateStandardMets(metsUri, "Missing Parent Test");
        createResult.Success.Should().BeTrue();

        var file = new WorkingFile
        {
            LocalPath = "objects/not-yet-created/readme.txt",
            Name = "readme.txt",
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            Size = 100,
            Modified = DateTime.UtcNow
        };

        var result = await metsManager.HandleSingleFileUpload(metsUri, file, createResult.Value!.ETag!);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        result.ErrorMessage.Should().Contain("objects/not-yet-created");
    }

    [Fact]
    public async Task Deleting_Non_Empty_Directory_Returns_BadRequest()
    {
        // MetsManager.DeleteFile checks div.Div.Count > 0 and returns BadRequest
        // with "Cannot delete a non-empty directory." Callers must delete all children
        // before removing the parent directory.

        var metsFi = new FileInfo("Outputs/delete-non-empty-dir.xml");
        var metsUri = new Uri(metsFi.FullName);
        var createResult = await metsManager.CreateStandardMets(metsUri, "Delete Non-Empty Dir Test");
        createResult.Success.Should().BeTrue();
        var eTag = createResult.Value!.ETag!;

        // Create a subdirectory
        var dir = new WorkingDirectory
        {
            LocalPath = "objects/sub-folder",
            Name = "sub-folder",
            Modified = DateTime.UtcNow
        };
        var dirResult = await metsManager.HandleCreateFolder(metsUri, dir, eTag);
        dirResult.Success.Should().BeTrue();

        // Parse to get a fresh ETag after the folder creation
        var parsed = await parser.GetMetsFileWrapper(metsUri);
        eTag = parsed.Value!.ETag!;

        // Add a file inside the subdirectory
        var file = new WorkingFile
        {
            LocalPath = "objects/sub-folder/readme.txt",
            Name = "readme.txt",
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            Size = 100,
            Modified = DateTime.UtcNow
        };
        var uploadResult = await metsManager.HandleSingleFileUpload(metsUri, file, eTag);
        uploadResult.Success.Should().BeTrue();

        var parsed2 = await parser.GetMetsFileWrapper(metsUri);
        eTag = parsed2.Value!.ETag!;

        // Attempt to delete the non-empty directory without removing the child first
        var deleteResult = await metsManager.HandleDeleteObject(metsUri, "objects/sub-folder", eTag);

        deleteResult.Success.Should().BeFalse();
        deleteResult.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        deleteResult.ErrorMessage.Should().Contain("non-empty");
    }

    [Fact]
    public async Task Editing_Third_Party_METS_Via_MetsManager_Returns_BadRequest()
    {
        // MetsManager must refuse to edit METS files not created by us.
        // FileSystemMetsStorage.GetFullMets checks the agent name and returns
        // BadRequest if it doesn't match Constants.MetsCreatorAgent.
        // This verifies the guard is exercised end-to-end through MetsManager,
        // not just at the parser level (MetsFileWrapper.Editable).

        var goobiMetsUri = new Uri(new FileInfo("Samples/goobi-wc-b29356350-2.xml").FullName);

        var file = new WorkingFile
        {
            LocalPath = "objects/b29356350_0001.jp2",
            Name = "b29356350_0001.jp2",
            ContentType = "image/jp2",
            Digest = "eb634d64ce8e6be5195174ceaef9ac9e19c37119f3b31618630aa633ccdbf68f",
            Size = 100,
            Modified = DateTime.UtcNow
        };

        // Pass null for eTag to bypass the ETag/concurrency check so the agent guard is reached.
        var result = await metsManager.HandleSingleFileUpload(goobiMetsUri, file, null!);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        result.ErrorMessage.Should().Contain(Constants.MetsCreatorAgent);
    }

    [Fact]
    public async Task Empty_Mets_Metadata_Dir_Contains_AdHoc_SubDirectory()
    {
        var metsFi = new FileInfo("Outputs/empty-mets-adhoc-struct.xml");
        var result = await metsManager.CreateStandardMets(new Uri(metsFi.FullName), "Ad-Hoc Structure Test");

        result.Success.Should().BeTrue();

        var metadataDir = result.Value!.PhysicalStructure!.Directories
            .Single(d => d.Name == FolderNames.Metadata);

        metadataDir.Directories.Should().HaveCount(1);
        metadataDir.Directories[0].Name.Should().Be(FolderNames.AdHoc);
        metadataDir.Directories[0].LocalPath.Should().Be(FolderNames.MetadataAdHoc);
    }

    [Fact]
    public async Task Empty_Mets_Has_AmdSec_Entry_For_AdHoc_Folder()
    {
        var metsFi = new FileInfo("Outputs/empty-mets-adhoc-amdsec.xml");
        var result = await metsManager.CreateStandardMets(new Uri(metsFi.FullName), "Ad-Hoc AmdSec Test");

        result.Success.Should().BeTrue();

        var xDoc = result.Value!.XDocument!;
        var expectedAdmId = MetsIds.Adm(FolderNames.MetadataAdHoc);
        var expectedTechId = MetsIds.Tech(FolderNames.MetadataAdHoc);

        var amdSec = xDoc.Descendants(XNames.MetsAmdSec)
            .SingleOrDefault(a => a.Attribute("ID")?.Value == expectedAdmId);

        amdSec.Should().NotBeNull($"expected an amdSec with ID '{expectedAdmId}'");

        var techMd = amdSec!.Descendants(XNames.MetsTechMD)
            .SingleOrDefault(t => t.Attribute("ID")?.Value == expectedTechId);

        techMd.Should().NotBeNull($"expected a techMD with ID '{expectedTechId}'");

        var originalName = techMd!.Descendants(XNames.PremisOriginalName).SingleOrDefault()?.Value;
        originalName.Should().Be(FolderNames.MetadataAdHoc);
    }

    [Fact]
    public async Task Empty_Mets_Metadata_Dir_AdHoc_Has_Correct_StructMap_Div()
    {
        var metsFi = new FileInfo("Outputs/empty-mets-adhoc-div.xml");
        var result = await metsManager.CreateStandardMets(new Uri(metsFi.FullName), "Ad-Hoc Div Test");

        result.Success.Should().BeTrue();

        var xDoc = result.Value!.XDocument!;
        var metsNs = XNames.mets;

        var metadataDiv = xDoc.Descendants(metsNs + "div")
            .SingleOrDefault(d => d.Attribute("LABEL")?.Value == FolderNames.Metadata
                                  && d.Attribute("TYPE")?.Value == Constants.DirectoryType);

        metadataDiv.Should().NotBeNull("the metadata div must exist in the structMap");

        var adHocDiv = metadataDiv!.Elements(metsNs + "div")
            .SingleOrDefault(d => d.Attribute("LABEL")?.Value == FolderNames.AdHoc
                                  && d.Attribute("TYPE")?.Value == Constants.DirectoryType);

        adHocDiv.Should().NotBeNull("the ad-hoc div must be a direct child of the metadata div");

        var expectedAdmId = MetsIds.Adm(FolderNames.MetadataAdHoc);
        adHocDiv!.Attribute("ADMID")?.Value.Should().Be(expectedAdmId);
    }

    /// <summary>
    /// Comprehensive snapshot assertion for <c>GetEmptyMets</c>. Verifies every built-in div
    /// and amdSec so that any regression (wrong label, wrong ID, wrong hierarchy, missing
    /// ad-hoc entry) is caught. Follows the AssertDirectoryDiv pattern used in
    /// MetsManagerDeepStructureTests (experimental/complex-mets-partial branch).
    /// </summary>
    [Fact]
    public async Task GetEmptyMets_Skeleton_Has_Correct_Complete_Structure()
    {
        var metsFi = new FileInfo("Outputs/empty-mets-skeleton.xml");
        var metsUri = new Uri(metsFi.FullName);
        var result = await metsManager.CreateStandardMets(metsUri, "Skeleton Assertion");
        result.Success.Should().BeTrue();

        // --- Parser round-trip ---

        var root = result.Value!.PhysicalStructure!;
        root.Directories.Should().HaveCount(2);

        var metadataDir = root.Directories.Single(d => d.Name == FolderNames.Metadata);
        var objectsDir  = root.Directories.Single(d => d.Name == FolderNames.Objects);

        objectsDir.Directories.Should().BeEmpty("objects starts with no subdirectories");
        metadataDir.Directories.Should().HaveCount(1, "metadata must contain only the ad-hoc subdir");

        var adHocDir = metadataDir.Directories.Single();
        adHocDir.Name.Should().Be(FolderNames.AdHoc);
        adHocDir.LocalPath.Should().Be(FolderNames.MetadataAdHoc);

        // --- Raw XML: total element counts ---

        var doc = result.Value.XDocument!;

        // 3 built-in amdSecs: objects, metadata, metadata/ad-hoc
        doc.Descendants(XNames.MetsAmdSec).Should().HaveCount(3,
            "empty METS must have exactly 3 amdSec entries (objects, metadata, metadata/ad-hoc)");

        // 4 divs: PHYS_ROOT + metadata + ad-hoc + objects
        doc.Descendants(XNames.MetsDiv).Should().HaveCount(4,
            "empty METS must have exactly 4 structMap divs (PHYS_ROOT, metadata, ad-hoc, objects)");

        // --- Per-div assertions (mirrors AssertDirectoryDiv in MetsManagerDeepStructureTests) ---

        AssertBuiltInDirectoryDiv(doc, FolderNames.Objects,       FolderNames.Objects);
        AssertBuiltInDirectoryDiv(doc, FolderNames.Metadata,      FolderNames.Metadata);
        AssertBuiltInDirectoryDiv(doc, FolderNames.MetadataAdHoc, FolderNames.AdHoc);

        // --- Hierarchy: ad-hoc must be a direct child of metadata, not of objects or PHYS_ROOT ---

        var metadataDiv = doc.Descendants(XNames.MetsDiv)
            .Single(d => d.Attribute("ID")?.Value == Constants.MetadataDivId);

        metadataDiv.Elements(XNames.MetsDiv).Should().HaveCount(1,
            "metadata div must have exactly one direct child (ad-hoc)");
        metadataDiv.Elements(XNames.MetsDiv).Single().Attribute("LABEL")?.Value
            .Should().Be(FolderNames.AdHoc);

        doc.Descendants(XNames.MetsDiv)
            .Single(d => d.Attribute("ID")?.Value == Constants.ObjectsDivId)
            .Elements(XNames.MetsDiv).Should().BeEmpty(
                "objects div must have no child divs in an empty METS");
    }

    /// <summary>
    /// Mirrors the <c>AssertDirectoryDiv</c> helper in <c>MetsManagerDeepStructureTests</c>
    /// (experimental/complex-mets-partial branch). Verifies that a mets:div with
    /// ID="PHYS_{localPath}", TYPE=Directory, LABEL=expectedLabel, and ADMID="ADM_{localPath}"
    /// exists, and that a matching mets:amdSec with ID="ADM_{localPath}" is present.
    /// </summary>
    private static void AssertBuiltInDirectoryDiv(XDocument doc, string localPath, string expectedLabel)
    {
        var physId = MetsIds.Phys(localPath);
        var admId  = MetsIds.Adm(localPath);

        var divEl = doc.Descendants(XNames.MetsDiv)
            .FirstOrDefault(d => d.Attribute("ID")?.Value == physId);
        divEl.Should().NotBeNull($"expected Directory div with ID='{physId}'");
        divEl!.Attribute("TYPE")?.Value.Should().Be(Constants.DirectoryType,
            $"div '{physId}' must have TYPE=Directory");
        divEl.Attribute("LABEL")?.Value.Should().Be(expectedLabel,
            $"div '{physId}' must have LABEL='{expectedLabel}'");
        divEl.Attribute("ADMID")?.Value.Should().Be(admId,
            $"div '{physId}' must have ADMID='{admId}'");

        doc.Descendants(XNames.MetsAmdSec)
            .Should().Contain(a => (string?)a.Attribute("ID") == admId,
                $"expected amdSec with ID='{admId}'");
    }

    /// <summary>
    /// RFC 009 decision B (#492): adding a file records which digests it had in the PREMIS fixity's
    /// messageDigestOriginator, and reading the METS back gives them again.
    /// </summary>
    [Fact]
    public async Task Adding_A_File_Records_Which_Digests_It_Had_And_They_Read_Back()
    {
        const string sha = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105";
        var metsUri = new Uri(new FileInfo("Outputs/mets-digest-sources.xml").FullName);
        var created = await metsManager.CreateStandardMets(metsUri, "Digest sources");
        created.Success.Should().BeTrue();

        var file = new WorkingFile
        {
            ContentType = "application/octet-stream",
            Digest = sha,
            DigestSource = DigestSources.S3Metadata,
            LocalPath = "objects/big.bin",
            Size = 9999,
            Name = "big.bin",
            Modified = DateTime.UtcNow,
            Metadata = [new DigestMetadata { Source = "BagIt", Digest = sha }]
        };
        var added = await metsManager.HandleSingleFileUpload(metsUri, file, created.Value!.ETag!);
        added.Success.Should().BeTrue(added.ErrorMessage);

        var xml = await System.IO.File.ReadAllTextAsync(metsUri.LocalPath, TestContext.Current.CancellationToken);
        xml.Should().Contain(">declared: S3 metadata, BagIt</premis:messageDigestOriginator>");

        var parsed = (await parser.GetMetsFileWrapper(metsUri)).Value!;
        var objectsDir = parsed.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects);
        var readBack = objectsDir.Files.Single();
        readBack.Digest.Should().Be(sha);
        readBack.DigestOriginator.Should().Be("declared: S3 metadata, BagIt");
    }

    [Fact]
    public async Task A_File_Whose_Digest_Sources_Arent_Known_Gets_No_Originator()
    {
        var metsUri = new Uri(new FileInfo("Outputs/mets-no-digest-sources.xml").FullName);
        var created = await metsManager.CreateStandardMets(metsUri, "No digest sources");
        var file = new WorkingFile
        {
            ContentType = "text/plain",
            Digest = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105",
            LocalPath = "objects/readme.txt", Size = 9, Name = "readme.txt", Modified = DateTime.UtcNow
        };
        (await metsManager.HandleSingleFileUpload(metsUri, file, created.Value!.ETag!)).Success.Should().BeTrue();

        (await System.IO.File.ReadAllTextAsync(metsUri.LocalPath, TestContext.Current.CancellationToken)).Should().NotContain("messageDigestOriginator");
        var parsed = (await parser.GetMetsFileWrapper(metsUri)).Value!;
        parsed.PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects).Files.Single()
            .DigestOriginator.Should().BeNull();
    }
    /// <summary>
    /// #528 review: a file preserved with its sources recorded, then exported and added to the METS
    /// again with the same digest, keeps the sources recorded before as well as gaining new ones.
    /// </summary>
    [Fact]
    public async Task Re_Adding_A_File_With_The_Same_Digest_Keeps_The_Sources_Recorded_Before()
    {
        const string sha = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105";
        var metsUri = new Uri(new FileInfo("Outputs/mets-digest-sources-readd.xml").FullName);
        var created = await metsManager.CreateStandardMets(metsUri, "Digest sources, re-added");
        var first = new WorkingFile
        {
            ContentType = "application/octet-stream", Digest = sha, DigestSource = DigestSources.S3,
            LocalPath = "objects/big.bin", Size = 9999, Name = "big.bin", Modified = DateTime.UtcNow,
            Metadata = [new DigestMetadata { Source = "BagIt", Digest = sha }]
        };
        (await metsManager.HandleSingleFileUpload(metsUri, first, created.Value!.ETag!)).Success.Should().BeTrue();

        var wrapper = (await parser.GetMetsFileWrapper(metsUri)).Value!;
        var again = new WorkingFile
        {
            ContentType = "application/octet-stream", Digest = sha, DigestSource = DigestSources.PlatformVerifiedCopy,
            LocalPath = "objects/big.bin", Size = 9999, Name = "big.bin", Modified = DateTime.UtcNow
        };
        (await metsManager.HandleSingleFileUpload(metsUri, again, wrapper.ETag!)).Success.Should().BeTrue();

        var readBack = (await parser.GetMetsFileWrapper(metsUri)).Value!
            .PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects).Files.Single();
        readBack.DigestOriginator.Should().Be("declared: BagIt; observed: S3, Platform verified copy");
    }
    /// <summary>
    /// #531 review: with no pipeline run, a declaration that disagrees with S3's own SHA-256 is the
    /// only metadata-level digest, so it is the one written to the METS. Nothing wrong is preserved:
    /// the diff refuses the file straight after (GetDiffImportJobHandler.DeclaredDigestDisagreement,
    /// which runs before the METS checks). This pins the behaviour, so the METS and the deposit page
    /// disagreeing in that window is expected, not a surprise.
    /// </summary>
    [Fact]
    public async Task With_No_Pipeline_A_Disagreeing_Declaration_Is_What_The_Mets_Records_Until_The_Diff_Refuses_It()
    {
        const string s3Sha = "801d4a031510adb61ae11412c1554fbaa769a6b4428225ad87a489f92889f105";
        var declared = new string('a', 64);
        var metsUri = new Uri(new FileInfo("Outputs/mets-declared-disagrees.xml").FullName);
        var created = await metsManager.CreateStandardMets(metsUri, "Declared digest disagrees");
        var file = new WorkingFile
        {
            ContentType = "text/plain", Digest = s3Sha, DigestSource = DigestSources.S3,
            LocalPath = "objects/b.txt", Size = 9, Name = "b.txt", Modified = DateTime.UtcNow,
            Metadata = [new DigestMetadata { Source = DigestSources.S3Metadata, Digest = declared }]
        };

        (await metsManager.HandleSingleFileUpload(metsUri, file, created.Value!.ETag!)).Success.Should().BeTrue();

        var readBack = (await parser.GetMetsFileWrapper(metsUri)).Value!
            .PhysicalStructure!.Directories.Single(d => d.Name == FolderNames.Objects).Files.Single();
        readBack.Digest.Should().Be(declared, "the declaration is the only metadata-level digest when no pipeline has run");
        readBack.DigestOriginator.Should().Be("declared: S3 metadata; observed: S3");
    }
}
