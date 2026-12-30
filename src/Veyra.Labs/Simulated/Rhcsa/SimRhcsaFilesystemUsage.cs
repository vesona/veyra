namespace Veyra.Labs.Simulated;

/// <summary>What mkfs says to an option it does not know, word for word from Rocky Linux 10.3.</summary>
public sealed partial class SimCommands
{
    private const string XfsUsage = """
        Usage: mkfs.xfs
        /* blocksize */		[-b size=num]
        /* config file */	[-c options=xxx]
        /* metadata */		[-m crc=0|1,finobt=0|1,uuid=xxx,rmapbt=0|1,reflink=0|1,
        			    inobtcount=0|1,bigtime=0|1,autofsck=xxx,
        			    metadir=0|1]
        /* quota */		[-m uquota|uqnoenforce,gquota|gqnoenforce,
        			    pquota|pqnoenforce]
        /* data subvol */	[-d agcount=n,agsize=n,file,name=xxx,size=num,
        			    (sunit=value,swidth=value|su=num,sw=num|noalign),
        			    sectsize=num,concurrency=num]
        /* force overwrite */	[-f]
        /* inode size */	[-i perblock=n|size=num,maxpct=n,attr=0|1|2,
        			    projid32bit=0|1,sparse=0|1,nrext64=0|1,
        			    exchange=0|1,max_atomic_write=n]
        /* no discard */	[-K]
        /* log subvol */	[-l agnum=n,internal,size=num,logdev=xxx,version=n
        			    sunit=value|su=num,sectsize=num,lazy-count=0|1,
        			    concurrency=num]
        /* label */		[-L label (maximum 12 characters)]
        /* naming */		[-n size=num,version=2|ci,ftype=0|1,parent=0|1]]
        /* no-op info only */	[-N]
        /* prototype file */	[-p fname]
        /* quiet */		[-q]
        /* realtime subvol */	[-r extsize=num,size=num,rtdev=xxx,rgcount=n,rgsize=n,
        			    concurrency=num,zoned=0|1,start=n,reserved=n]
        /* sectorsize */	[-s size=num]
        /* version */		[-V]
        			devicename
        <devicename> is required unless -d name=xxx is given.
        <num> is xxx (bytes), xxxs (sectors), xxxb (fs blocks), xxxk (xxx KiB),
              xxxm (xxx MiB), xxxg (xxx GiB), xxxt (xxx TiB) or xxxp (xxx PiB).
        <value> is xxx (512 byte blocks).
        """;

    private const string ExtUsage = """
        Usage: {0} [-c|-l filename] [-b block-size] [-C cluster-size]
        	[-i bytes-per-inode] [-I inode-size] [-J journal-options]
        	[-G flex-group-size] [-N number-of-inodes] [-d root-directory|tarball]
        	[-m reserved-blocks-percentage] [-o creator-os]
        	[-g blocks-per-group] [-L volume-label] [-M last-mounted-directory]
        	[-O feature[,...]] [-r fs-revision] [-E extended-option[,...]]
        	[-t fs-type] [-T usage-type ] [-U UUID] [-e errors_behavior][-z undo_file]
        	[-jnqvDFSV] device [blocks-count]
        """;

    private const string FatUsage = """
        Usage: mkfs.vfat [OPTIONS] TARGET [BLOCKS]
          -F SIZE         Select FAT size SIZE (12, 16 or 32)
          -n LABEL        Set volume name to LABEL (up to 11 characters long)
        mkfs.fat 4.2 (2021-01-31)
        """;

    // The letters each program takes: first those that stand alone, then those with a value behind them.
    private static (string Alone, string Valued) MkfsLetters(string type) => type switch
    {
        "xfs" => ("fKNqV", "bcdilLmnprs"),
        "vfat" or "fat" => ("aAcCIv", "bDfFghilmMnrRsS"),
        _ => ("cDFjnqSvV", "bCdeEgGiIJlLmMNoOrtTUz"),
    };

    private static Result MkfsRefuses(string type, char letter, bool withoutValue) => Fail(
        $"mkfs.{type}: {(withoutValue ? "option requires an argument" : "invalid option")} -- '{letter}'\n" + type switch
        {
            "xfs" => $"unknown option -{letter} \n{XfsUsage}",
            "vfat" or "fat" => FatUsage,
            _ => ExtUsage.Replace("{0}", "mkfs." + type, StringComparison.Ordinal),
        });
}
