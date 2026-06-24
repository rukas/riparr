# Automated Disc Ripper with DiscDB Integration

A PowerShell script that automates the ripping of Blu-ray, DVD, and 4K UHD discs using MakeMKV with intelligent file naming based on DiscDB metadata, with automatic fallback to Amazon and disc labels.

## Features

- **Robust Metadata Lookup**:
  - **Content Hash**: Matches disc content directly to DiscDB releases (most accurate).
  - **DiscDB**: Queries by UPC or ASIN.
  - **Amazon Fallback**: Scrapes Amazon for Title, Year, and Cover Art if DiscDB fails.
  - **Disc Label**: Falls back to the internal disc label if all online lookups fail.
- **Automated Cover Art**: Automatically saves the release poster as `front.jpg`.
- **Smart File Naming**: Matches DiscDB metadata for proper file naming (e.g., "Show Name S01E01 Episode Title").
- **Detailed Logging**: Logs all actions to both the console and a `ripper.log` file for easy troubleshooting. Debug logs are hidden by default but captured in the file.
- **Smart Folder Organization**: Creates structured folders using the Release Title and Year.
- **Multiple Format Support**: Works with DVD, Blu-ray, and 4K UHD discs.
- **Multi-Disc Support**: Interactive workflow for processing multi-disc releases with shared metadata caching.

## Prerequisites

1. **MakeMKV**: Install from [makemkv.com](https://www.makemkv.com/)
   - Default installation path: `C:\Program Files (x86)\MakeMKV\makemkvcon64.exe`
   - Ensure you have a valid license key

2. **PowerShell**: Windows PowerShell 5.1 (included with Windows 10/11) or PowerShell 7+

3. **Internet connection**: Required for DiscDB API queries, Amazon scraping, and cover art downloads.

## Installation

1. Clone or download this repository
2. Ensure MakeMKV is installed
3. No additional dependencies required

## Usage

### Basic Usage

```powershell
.\Rip-Disc.ps1 -UPC "123456789012"
```

### Advanced Usage

```powershell
.\Rip-Disc.ps1 -UPC "123456789012" `
               -OutputPath "D:\Rips" `
               -DriveIndex 0 `
               -MinLength 600
```

### Parameters

- **`-UPC`** (Required): The Universal Product Code of the disc.
- **`-OutputPath`** (Optional): Base directory for output files (default: `.\Output`).
- **`-MakeMKVPath`** (Optional): Path to makemkvcon64.exe (default: standard installation path).
- **`-DriveIndex`** (Optional): Drive index to use (default: 0).
- **`-MinLength`** (Optional): Minimum title length in seconds (default: 20).
- **`-Eject`** (Optional): Eject the disc after ripping (default: `$true`).
- **`-MetadataOnly`** (Switch): Generates `disc_summary.txt` only without ripping video.

## How It Works

The script employs a prioritized waterfall approach to identify the disc:

1. **Content Hash Lookup**: Calculates a hash of the disc structure to find an exact match in DiscDB.
   > **Note:** As of this writing, DiscDB's public GraphQL API returns a server-side error for
   > content-hash queries (the lookup fails for every client, including DiscDB's own site). The
   > script handles this gracefully and falls through to the UPC/Amazon tiers below, so ripping
   > still works — it just can't use the most precise match until the upstream API is fixed.
2. **DiscDB UPC Lookup**: Queries DiscDB using the provided UPC.
3. **Amazon Lookup (Bridge)**:
   - Queries Amazon with the UPC to find the ASIN.
   - **DiscDB ASIN Lookup**: Uses the found ASIN to check DiscDB again.
   - **Amazon Metadata Fallback**: If still not in DiscDB, scrapes Title, Year, and Format directly from Amazon.
4. **Disc Label Fallback**: If all else fails, reads the internal volume label from the disc.

### File Organization & Naming

The layout is `Output/<Media Title (Year)>/<Release Title>/Disc_<n>/`, with cover art and
metadata files saved alongside the ripped titles inside each disc folder.

**Matched in DiscDB:**
Full metadata support. Files are named precisely:
```
Output/
└── Movie Title (Year)/
    └── Movie Title (Year) 4K/
        └── Disc_0/
            ├── front.jpg
            ├── disc_summary.txt
            ├── makemkv_output.txt
            ├── title_mapping.csv
            └── Movie Title (Year).mkv
```
or for TV:
```
            └── Show Name S01E01 Episode Title.mkv
```

**Matched via Amazon (No DiscDB Entry):**
Folder is named correctly, but files use generic numbering:
```
Output/
└── Movie Title (Year)/
    └── 2019-4k/
        └── Disc_0/
            ├── front.jpg
            └── Title_00.mkv
```

**Unknown Release (Label Fallback):**
Uses the disc label for the release folder name:
```
Output/
└── DISC_LABEL (Year)/
    └── DISC_LABEL (Label)/
        └── Disc_0/
            └── Title_00.mkv
```

## Troubleshooting

### "MakeMKV not found"
- Verify MakeMKV installation path.
- Use `-MakeMKVPath` to specify a custom location.

### "Could not find ASIN for UPC"
- Verify the UPC is correct.
- Ensure the item is listed on Amazon.com.
- If it's a very new or obscure release, manual entry in DiscDB might be required first.

### "No Release found..."
- The script will fall back to using the Disc Label. You can proceed with ripping, then rename files manually or submit data to DiscDB.

### Debugging
- Check `ripper.log` in the script directory for detailed execution logs, including debug-level information that may not appear in the console.
- Run with the `-Debug` switch to see verbose output in the console.

## Testing

The `Tests/` folder contains two kinds of scripts:

- **Offline unit tests** (no disc or network needed) — assertion-based, safe to run anywhere:
  ```powershell
  pwsh -File .\Tests\Test-ParseMakeMKVOutput.ps1
  pwsh -File .\Tests\Test-TitleMapping.ps1
  pwsh -File .\Tests\Test-UnitHelpers.ps1
  ```
  These load the script's functions without running the main loop (via `Tests\_LoadRipperFunctions.ps1`) and exit non-zero on failure.
- **Live smoke tests** (require a disc and/or the DiscDB API) — `Test-ASINLookup.ps1`, `Test-ContentHashLookup.ps1`, `Test-DriveAccess.ps1`, `Test-HashCalculation.ps1`, `Test-ItemTypes.ps1`. These print results for manual inspection. The content-hash ones currently surface the upstream API issue noted above.

## License
This script is provided as-is for personal use. Ensure you have legal rights to rip any media you own.
