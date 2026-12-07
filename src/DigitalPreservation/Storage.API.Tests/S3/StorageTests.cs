using Amazon.S3;
using Amazon.S3.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Transit;
using FakeItEasy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Storage.Repository.Common;
using System.Net;
using System.Text;
using System.Text.Json;


namespace Storage.API.Tests.S3;

public class StorageTests
{
    private readonly IAmazonS3 s3Client;
    private readonly IOptions<AwsStorageOptions> options;
    private readonly ILogger<Repository.Common.Storage> logger;
    private readonly IStorage storage;

    public StorageTests()
    {
        s3Client = A.Fake<IAmazonS3>();
        options = A.Fake<IOptions<AwsStorageOptions>>();
        logger = A.Fake<ILogger<Repository.Common.Storage>>();
        storage = new Repository.Common.Storage(s3Client, options, logger);
    }

    [Fact]
    public async Task InitialiseObject()
    {
        
        storage.Should().NotBeNull(); }

    [Fact] public async Task GetWorkingFilesLocation_FileExistsConflict()
    {
        var expectedPath = @"C:\temp\working";
        A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = expectedPath
        });


        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
            }));

        // Provide required parameters for GetWorkingFilesLocation
        var idPart = "testId";
        var templateType = TemplateType.None;
        var result = await storage.GetWorkingFilesLocation(idPart, templateType);

        // Adjust assertion as needed based on actual return type
        result.Failure.Should().BeTrue();
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("Conflict");

    }


    [Fact]
    public async Task GetWorkingFilesLocation_Saves3File()
    {
        var expectedPath = @"C:\temp\working";
        _ = A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = expectedPath
        });


        //File doesn't exist
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });


        // Simulate successful PutObjectAsync
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new PutObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));
        
        // Provide required parameters for GetWorkingFilesLocation
        var idPart = "testId";
        var templateType = TemplateType.RootLevel;
        var result = await storage.GetWorkingFilesLocation(idPart, templateType);

        // Adjust assertion as needed based on actual return type
        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }


    [Fact]
    public async Task GetWorkingFilesLocation_Saves3FileBagIt()
    {
        var expectedPath = @"C:\temp\working";
        _ = A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = expectedPath
        });


        //File doesn't exist
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });
        
        // Simulate successful PutObjectAsync
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new PutObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        // Provide required parameters for GetWorkingFilesLocation
        var idPart = "testId";
        var templateType = TemplateType.BagIt;
        var result = await storage.GetWorkingFilesLocation(idPart, templateType);

        // Adjust assertion as needed based on actual return type
        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }


    [Fact]
    public async Task GetWorkingFilesLocation_SkipsMetadataFolders_WhenCreateMetadataFoldersFalse()
    {
        // LPII-133: for a deposit against an existing Archival Group, CreateDepositBase passes
        // createMetadataFolders=false so the metadata/ad-hoc folders aren't scaffolded in S3 ahead of
        // the (possibly historic/third-party) METS that arrives later via export.
        var expectedPath = @"C:\temp\working";
        A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = expectedPath
        });

        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });

        var putRequests = new List<PutObjectRequest>();
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Invokes((PutObjectRequest req, CancellationToken _) => putRequests.Add(req))
            .Returns(Task.FromResult(new PutObjectResponse
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var idPart = "testId";
        var result = await storage.GetWorkingFilesLocation(idPart, TemplateType.RootLevel, null, createMetadataFolders: false);

        result.Success.Should().BeTrue();
        putRequests.Should().NotContain(r => r.Key.Contains("metadata"));
        putRequests.Should().Contain(r => r.Key.EndsWith("objects/"));
    }

    [Fact]
    public async Task GetWorkingFilesLocation_CreatesMetadataFolders_WhenCreateMetadataFoldersTrue()
    {
        var expectedPath = @"C:\temp\working";
        A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = expectedPath
        });

        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });

        var putRequests = new List<PutObjectRequest>();
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Invokes((PutObjectRequest req, CancellationToken _) => putRequests.Add(req))
            .Returns(Task.FromResult(new PutObjectResponse
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var idPart = "testId";
        var result = await storage.GetWorkingFilesLocation(idPart, TemplateType.RootLevel, null, createMetadataFolders: true);

        result.Success.Should().BeTrue();
        putRequests.Should().Contain(r => r.Key.EndsWith("metadata/"));
        putRequests.Should().Contain(r => r.Key.EndsWith("metadata/ad-hoc/"));
    }

    [Fact]
    public async Task GetWorkingFilesLocation_CarvesInWorkingRoot_WhenSupplied()
    {
        // Per-caller deposit routing (RFC-0001 §8): an explicit workingRoot (a bucket name in
        // this implementation) overrides the default for everything created at carve-out time.
        A.CallTo(() => options.Value).Returns(new AwsStorageOptions
        {
            DefaultWorkingBucket = "default-bucket"
        });

        var getRequests = new List<GetObjectRequest>();
        A.CallTo(() => s3Client.GetObjectAsync(A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Invokes((GetObjectRequest req, CancellationToken _) => getRequests.Add(req))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });

        var putRequests = new List<PutObjectRequest>();
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Invokes((PutObjectRequest req, CancellationToken _) => putRequests.Add(req))
            .Returns(Task.FromResult(new PutObjectResponse
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var result = await storage.GetWorkingFilesLocation(
            "testId", TemplateType.RootLevel, "caller-bucket");

        result.Success.Should().BeTrue();
        result.Value!.Host.Should().Be("caller-bucket");
        getRequests.Should().OnlyContain(r => r.BucketName == "caller-bucket"); // the exists pre-check
        putRequests.Should().NotBeEmpty();
        putRequests.Should().OnlyContain(r => r.BucketName == "caller-bucket");
    }

    [Fact]
    public async Task GetWorkingFilesLocation_CarvesInDefaultBucket_WhenNoWorkingRoot()
    {
        // Storage captures options.Value at construction, so build one with real options here
        // rather than configuring the class-level fake after the fact.
        var defaultingStorage = new Repository.Common.Storage(
            s3Client,
            Options.Create(new AwsStorageOptions { DefaultWorkingBucket = "default-bucket" }),
            logger);

        A.CallTo(() => s3Client.GetObjectAsync(A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });

        var putRequests = new List<PutObjectRequest>();
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Invokes((PutObjectRequest req, CancellationToken _) => putRequests.Add(req))
            .Returns(Task.FromResult(new PutObjectResponse
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var result = await defaultingStorage.GetWorkingFilesLocation(
            "testId", TemplateType.RootLevel);

        result.Success.Should().BeTrue();
        result.Value!.Host.Should().Be("default-bucket");
        putRequests.Should().NotBeEmpty();
        putRequests.Should().OnlyContain(r => r.BucketName == "default-bucket");
    }

    [Fact]
    public async Task EmptyStorageLocation_Refuses_NonDepositsLocation()
    {
        var result = await storage.EmptyStorageLocation(
            new UriBuilder("s3://some-bucket/exports/thing/").Uri, CancellationToken.None);

        result.Failure.Should().BeTrue();
        result.ErrorCode.Should().Be("BadRequest");
        A.CallTo(() => s3Client.ListObjectsV2Async(A<ListObjectsV2Request>.Ignored, A<CancellationToken>.Ignored))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task EmptyStorageLocation_Allows_DepositsLocation()
    {
        A.CallTo(() => s3Client.ListObjectsV2Async(A<ListObjectsV2Request>.Ignored, A<CancellationToken>.Ignored))
            .Returns(Task.FromResult(new ListObjectsV2Response { S3Objects = new List<S3Object>() }));

        var result = await storage.EmptyStorageLocation(
            new UriBuilder("s3://some-bucket/deposits/dep-1/").Uri, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Value!.ObjectsToDelete.Should().Be(0);
    }

    [Fact]
    public async Task GetListing()
    {
        A.CallTo(() => s3Client.ListObjectsV2Async(
            A<ListObjectsV2Request>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new ListObjectsV2Response()
            {
                S3Objects = new List<S3Object>
                {
                    new S3Object { Key = "testId/file1.txt" },
                    new S3Object { Key = "testId/file2.txt" }
                }
            }));

        var uri = new Uri("https://example-bucket.s3.amazonaws.com/mets/mets.xml");
        var subpath = "/mets/mets/mets";
        var result = await storage.GetListing(uri, subpath);

        result.Count.Should().Be(2);
    }

    [Fact]
    public async Task Exists()
    {
        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
            }));
        
        var uri = new Uri("https://example-bucket.s3.amazonaws.com/mets/mets.xml");
        var result = await storage.Exists(uri);
        result.Should().BeTrue();

    }

    [Fact] 
    public async Task NotExists()
    {
        //File doesn't exist
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Throws(new AmazonS3Exception("Not found")
            {
                ErrorCode = "NotFound",
                StatusCode = HttpStatusCode.NotFound
            });
        
        var uri = new Uri("https://example-bucket.s3.amazonaws.com/mets/mets.xml");
        var result = await storage.Exists(uri);
        result.Should().BeFalse();
    }


    [Fact]
    public async Task AddToDepositFileSystem_Success()
    {
        var dir = new WorkingDirectory
        {
            LocalPath = "/some/local/path",
            Name = "name.txt",
            Modified = DateTime.Now
        };

        var serializedDir = JsonSerializer.Serialize(dir);

        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(serializedDir))
                
            }));


        // Simulate successful PutObjectAsync
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new PutObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var uri = new UriBuilder("s3://folder/folder/somefile.txt").Uri;


  
        var result = await storage.AddToDepositFileSystem(uri, dir, CancellationToken.None);

        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }



    [Fact]
    public async Task AddToDepositFileSystem_BadWorkingDir()
    {
        var dir = new WorkingDirectory
        {
            LocalPath = "/some/local/path",
            Name = "name.txt",
            Modified = DateTime.Now
        };

        var uri = new UriBuilder("s3://folder/folder/somefile.txt").Uri;

        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes("bad"))

            }));


        // Simulate successful PutObjectAsync
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new PutObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

       
        var result = await storage.AddToDepositFileSystem(uri, dir, CancellationToken.None);

        result.Failure.Should().BeTrue();
        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task AddToDepositFileSystem_SavesNewFile()
    {
        var dir = new WorkingDirectory
        {
            LocalPath = "/some/local/path",
            Name = "name.txt",
            Modified = DateTime.Now
        };

        var file = new WorkingFile()
        {
            LocalPath = "/some/local/path/file.txt",
            Name = "file.txt",
            Modified = DateTime.Now,
            Size = 1234,
            ContentType = "text/plain"
        };

        var serializedDir = JsonSerializer.Serialize(dir);
        var uri = new UriBuilder("s3://folder/folder/somefile.txt").Uri;

        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(serializedDir))

            }));


        // Simulate successful PutObjectAsync
        A.CallTo(() => s3Client.PutObjectAsync(A<PutObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new PutObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.Created,
            }));

        var result = await storage.AddToDepositFileSystem(uri, file, CancellationToken.None);

        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task AddToDepositFileSystem_SavesNewFile_Error()
    {
        var file = new WorkingFile()
        {
            LocalPath = "/some/local/path/file.txt",
            Name = "file.txt",
            Modified = DateTime.Now,
            Size = 1234,
            ContentType = "text/plain"
        };

        var uri = new UriBuilder("s3://folder/folder/somefile.txt").Uri;
        var result = await storage.AddToDepositFileSystem(uri, file, CancellationToken.None);

        result.Failure.Should().BeTrue();
        result.Success.Should().BeFalse();
    }


    [Fact]
    public async Task DeleteFromDepositFileSystem()
    {
        var uri = new UriBuilder("s3://b/b/b/b.rxt").Uri;
        var path = "/src/";
        var errorFound = false;

        var dir = new WorkingDirectory
        {
            LocalPath = "/some/local/path",
            Name = "name.txt",
            Modified = DateTime.Now
        };

        var serializedDir = JsonSerializer.Serialize(dir);


        //File exists
        A.CallTo(() => s3Client.GetObjectAsync(
                A<GetObjectRequest>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new GetObjectResponse()
            {
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(serializedDir))

            }));
        
        var result = await storage.DeleteFromDepositFileSystem(uri, path, errorFound , CancellationToken.None);

        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task GenerateDepositFileSystem_CreatesNewFileSystem()
    {
        var uri = new UriBuilder("s3://b/b/b/b.rxt").Uri;

        A.CallTo(() => s3Client.ListObjectsV2Async(
                A<ListObjectsV2Request>.Ignored, CancellationToken.None))
            .Returns(Task.FromResult(new ListObjectsV2Response()
            {
                S3Objects = new List<S3Object>
                {
                    new S3Object { Key = "testId/file1.txt", LastModified = DateTime.UtcNow },
                    new S3Object { Key = "testId/file2.txt", LastModified = DateTime.UtcNow }
                }
            }));

        var result = await storage.GenerateDepositFileSystem(uri, false, null, CancellationToken.None);
        
        result.Failure.Should().BeFalse();
        result.Success.Should().BeTrue();
    }

    /// <summary>
    /// #492, RFC 009 decision A. A file uploaded in parts with --checksum-algorithm SHA256 has a
    /// COMPOSITE checksum ("…=-3"). Decoding it threw, and the whole deposit's file listing failed
    /// ("Unable to get combined directory"). It must instead give that one file no S3 digest, and
    /// leave the others alone.
    /// </summary>
    [Fact]
    public async Task GenerateDepositFileSystem_Ignores_A_Composite_Sha256_And_Keeps_Full_Object_Ones()
    {
        var uri = new Uri("s3://deposits-bucket/deposits/abc123/");
        A.CallTo(() => s3Client.ListObjectsV2Async(A<ListObjectsV2Request>._, A<CancellationToken>._))
            .Returns(new ListObjectsV2Response
            {
                S3Objects =
                [
                    new S3Object { Key = "deposits/abc123/objects/multipart.bin", Size = 20 << 20, LastModified = DateTime.UtcNow },
                    new S3Object { Key = "deposits/abc123/objects/single.txt", Size = 11, LastModified = DateTime.UtcNow }
                ]
            });
        A.CallTo(() => s3Client.GetObjectMetadataAsync(
                A<GetObjectMetadataRequest>.That.Matches(r => r.Key.EndsWith("multipart.bin")), A<CancellationToken>._))
            .Returns(new GetObjectMetadataResponse
            {
                ChecksumSHA256 = "28x0Qv2GPhyoiPhdfrpVMFUX7OfLZpJn/7fd0dqxW3M=-3",
                ChecksumType = ChecksumType.COMPOSITE
            });
        A.CallTo(() => s3Client.GetObjectMetadataAsync(
                A<GetObjectMetadataRequest>.That.Matches(r => r.Key.EndsWith("single.txt")), A<CancellationToken>._))
            .Returns(new GetObjectMetadataResponse
            {
                ChecksumSHA256 = "uU0nuZNNPgilLlLX2n2r+sSE7+N6U4DukIj3rOLvzek=",
                ChecksumType = ChecksumType.FULL_OBJECT
            });

        var result = await storage.GenerateDepositFileSystem(uri, false, null, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        var objects = result.Value!.Directories.Single(d => d.LocalPath == "objects");
        objects.Files.Single(f => f.LocalPath == "objects/multipart.bin").Digest.Should().BeNull();
        objects.Files.Single(f => f.LocalPath == "objects/single.txt").Digest
            .Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Fact]
    public async Task GetExpectedDigest_Refuses_A_Composite_Sha256_As_Missing_Rather_Than_Throwing()
    {
        var origin = new Uri("s3://deposits-bucket/deposits/abc123/objects/multipart.bin");
        A.CallTo(() => s3Client.GetObjectAttributesAsync(A<GetObjectAttributesRequest>._, A<CancellationToken>._))
            .Returns(new GetObjectAttributesResponse
            {
                Checksum = new Checksum
                {
                    ChecksumSHA256 = "28x0Qv2GPhyoiPhdfrpVMFUX7OfLZpJn/7fd0dqxW3M=-3",
                    ChecksumType = ChecksumType.COMPOSITE
                }
            });

        var result = await storage.GetExpectedDigest(origin, null);

        result.Failure.Should().BeTrue();
        result.ErrorMessage.Should().Contain("does not have SHA256 Checksum");
    }

    private const string HelloWorldBase64 = "uU0nuZNNPgilLlLX2n2r+sSE7+N6U4DukIj3rOLvzek=";
    private const string HelloWorldHex = "b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9";
    private static readonly string Declared = new('a', 64);

    /// <summary>
    /// RFC 009 decision A (#492): a declared x-amz-meta-sha256 is the file's deposit digest when S3
    /// has no SHA-256 of the whole file - none at all, or a composite one - and S3's own whole-file
    /// SHA-256 wins when there is one.
    /// </summary>
    [Theory]
    [InlineData(null, null, true)]                                  // no S3 SHA-256 (plain aws s3 cp)
    [InlineData("28x0Qv2GPhyoiPhdfrpVMFUX7OfLZpJn/7fd0dqxW3M=-3", "COMPOSITE", true)]
    [InlineData(HelloWorldBase64, "FULL_OBJECT", false)]
    public async Task GenerateDepositFileSystem_Uses_A_Declared_Sha256_Only_Without_A_Whole_File_One(
        string? checksumSha256, string? checksumType, bool declaredWins)
    {
        var response = new GetObjectMetadataResponse
        {
            ChecksumSHA256 = checksumSha256,
            ChecksumType = checksumType is null ? null : new ChecksumType(checksumType)
        };
        response.Metadata.Add("x-amz-meta-sha256", Declared.ToUpperInvariant());

        var digest = await DigestOfOneFile(response);

        digest.Should().Be(declaredWins ? Declared : HelloWorldHex);
        lastFile!.DigestSource.Should().Be(declaredWins ? "S3 metadata" : "S3", "decision B records where the digest came from");
    }

    [Theory]
    [InlineData("not-a-digest")]
    [InlineData("abc123")]
    public async Task GenerateDepositFileSystem_Ignores_A_Declared_Value_That_Is_Not_A_Sha256(string declared)
    {
        var response = new GetObjectMetadataResponse();
        response.Metadata.Add("x-amz-meta-sha256", declared);

        (await DigestOfOneFile(response)).Should().BeNull();
        lastFile!.DigestSource.Should().BeNull();
    }

    private async Task<string?> DigestOfOneFile(GetObjectMetadataResponse response, Action<WorkingBase>? decorator = null)
    {
        A.CallTo(() => s3Client.ListObjectsV2Async(A<ListObjectsV2Request>._, A<CancellationToken>._))
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "deposits/abc123/objects/big.bin", Size = 6L << 30, LastModified = DateTime.UtcNow }]
            });
        A.CallTo(() => s3Client.GetObjectMetadataAsync(A<GetObjectMetadataRequest>._, A<CancellationToken>._)).Returns(response);

        var result = await storage.GenerateDepositFileSystem(new Uri("s3://deposits-bucket/deposits/abc123/"), false, decorator, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        lastFile =result.Value!.Directories.Single(d => d.LocalPath == "objects").Files.Single();
        return lastFile.Digest;
    }

    private WorkingFile? lastFile;
    [Fact]
    public async Task GenerateDepositFileSystem_Records_The_Platforms_Own_Label_As_A_Verified_Copy_Not_A_Declaration()
    {
        // #528 review: an exported large file carries the platform's label, marked as its own (#527).
        var response = new GetObjectMetadataResponse();
        response.Metadata.Add("x-amz-meta-sha256", Declared);
        response.Metadata.Add("x-amz-meta-sha256-source", "platform-verified-copy");

        (await DigestOfOneFile(response)).Should().Be(Declared);
        lastFile!.DigestSource.Should().Be("Platform verified copy");
    }
    // #492, Tom's decision (RFC 009 amended in digital-preservation-docs#99): when an object has S3's
    // own whole-file SHA-256 and a declared one, both are kept, so they must agree.

    private static GetObjectMetadataResponse FullObjectWithDeclaration(string declared, bool platformCopy = false)
    {
        var response = new GetObjectMetadataResponse { ChecksumSHA256 = HelloWorldBase64, ChecksumType = ChecksumType.FULL_OBJECT };
        response.Metadata.Add("x-amz-meta-sha256", declared);
        if (platformCopy)
        {
            response.Metadata.Add("x-amz-meta-sha256-source", "platform-verified-copy");
        }
        return response;
    }

    private static List<DigitalPreservation.Common.Model.Transit.Extensions.Metadata.DigestMetadata> Declarations(WorkingFile file) =>
        file.Metadata.OfType<DigitalPreservation.Common.Model.Transit.Extensions.Metadata.DigestMetadata>().ToList();

    [Fact]
    public async Task GenerateDepositFileSystem_Keeps_A_Declaration_That_Agrees_With_S3_As_A_Second_Source()
    {
        (await DigestOfOneFile(FullObjectWithDeclaration(HelloWorldHex))).Should().Be(HelloWorldHex);

        lastFile!.DigestSource.Should().Be("S3");
        Declarations(lastFile).Should().ContainSingle(m => m.Source == "S3 metadata" && m.Digest == HelloWorldHex);
        DigestSources.Describe(lastFile.GetDigestSources()).Should().Be("declared: S3 metadata; observed: S3");
    }

    [Fact]
    public async Task GenerateDepositFileSystem_Keeps_A_Declaration_That_Disagrees_And_The_Deposit_Is_Still_Read()
    {
        // The diff stops it; reading the deposit must not (#524's lesson).
        (await DigestOfOneFile(FullObjectWithDeclaration(Declared))).Should().Be(HelloWorldHex);

        Declarations(lastFile!).Should().ContainSingle(m => m.Source == "S3 metadata" && m.Digest == Declared);
    }

    [Fact]
    public async Task GenerateDepositFileSystem_Ignores_A_Malformed_Declaration_Beside_S3s_Own_Sha256()
    {
        (await DigestOfOneFile(FullObjectWithDeclaration("not-a-digest"))).Should().Be(HelloWorldHex);

        Declarations(lastFile!).Should().BeEmpty();
    }

    [Fact]
    public async Task GenerateDepositFileSystem_Holds_The_Platforms_Own_Label_To_The_Same_Rule()
    {
        (await DigestOfOneFile(FullObjectWithDeclaration(Declared, platformCopy: true))).Should().Be(HelloWorldHex);

        Declarations(lastFile!).Should().ContainSingle(m => m.Source == "Platform verified copy" && m.Digest == Declared);
    }

    [Fact]
    public async Task GenerateDepositFileSystem_Keeps_The_Declaration_When_The_Decorator_Replaces_The_Files_Metadata()
    {
        await DigestOfOneFile(FullObjectWithDeclaration(HelloWorldHex), decorator: wb => wb.Metadata = []);

        Declarations(lastFile!).Should().ContainSingle(m => m.Source == "S3 metadata");
    }
}
