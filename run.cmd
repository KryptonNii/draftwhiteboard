@echo off
rem Build and run DraftWhiteboard from source (requires the .NET 10 SDK).
dotnet run -c Release --project "%~dp0src\DraftWhiteboard\DraftWhiteboard.csproj"
