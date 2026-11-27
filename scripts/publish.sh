#!/usr/bin/env bash
set -euo pipefail
task_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$task_root"
dotnet test tests/RoomLink.Tests/RoomLink.Tests.csproj -c Release --nologo
rm -rf -- artifacts/RoomLink-win-x64
dotnet publish src/RoomLink.Desktop/RoomLink.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o artifacts/RoomLink-win-x64 --nologo
cp docs/README-WINDOWS.txt docs/WINDOWS-VALIDATION.md artifacts/RoomLink-win-x64/
cp docs/settings.example.json artifacts/RoomLink-win-x64/
cp -R docs/licenses artifacts/RoomLink-win-x64/
cp docs/THIRD-PARTY-NOTICES.txt artifacts/RoomLink-win-x64/
python3 - <<'PY'
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
import hashlib
folder = Path('artifacts/RoomLink-win-x64')
archive = Path('artifacts/RoomLink-win-x64.zip')
for pdb in folder.glob('*.pdb'):
    pdb.unlink()
with ZipFile(archive, 'w', ZIP_DEFLATED) as output:
    for file in sorted(folder.rglob('*')):
        if file.is_file():
            output.write(file, file.relative_to(folder))
checksum = hashlib.sha256(archive.read_bytes()).hexdigest()
archive.with_suffix('.zip.sha256').write_text(f'{checksum}  {archive.name}\n')
print(f'{archive}: {archive.stat().st_size / 1024 / 1024:.1f} MiB, SHA256 {checksum}')
PY
