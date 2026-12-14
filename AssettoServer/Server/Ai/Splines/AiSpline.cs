using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using AssettoServer.Utils;
using DotNext.IO.MemoryMappedFiles;
using DotNext.Runtime.InteropServices;
using Serilog;
using Supercluster.KDTree;

namespace AssettoServer.Server.Ai.Splines;

public sealed class AiSpline : IDisposable
{
    public const int SupportedVersion = 3;
    
    private readonly MemoryMappedFile _file;
    private readonly IMappedMemory _fileAccessor;
    private readonly Pointer<SplinePoint> _pointsPointer;
    private readonly Pointer<SplineJunction> _junctionsPointer;
    private readonly IMemoryOwner<Vector3> _treePointsOwner;
    private readonly IMemoryOwner<int> _treeNodesOwner;
    private readonly nint _lanesOffset;
    private readonly AiSplineHeader _header;
    private readonly KDTree<int> _kdTree;
    
    public ReadOnlySpan<SplinePoint> Points => _pointsPointer.AsSpan(_header.NumPoints);
    public ReadOnlySpan<SplineJunction> Junctions => _junctionsPointer.AsSpan(_header.NumJunctions);
    public SlowestAiStates SlowestAiStates { get; }
    public SplinePointOperations Operations => new(Points);
    
    public AiSpline(string path)
    {
        Log.Debug("Mapping cached AI spline {Path} to memory", Path.GetFileName(path));
        
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _fileAccessor = _file.CreateMemoryAccessor(0, 0, MemoryMappedFileAccess.Read);
        _fileAccessor.Prefault();
        
        nint offset = 0;
        
        _header = MemoryMarshal.Read<AiSplineHeader>(_fileAccessor.Bytes);
        offset += Marshal.SizeOf<AiSplineHeader>();

        if (_header.Version != SupportedVersion)
        {
            throw new InvalidOperationException("Unsupported AI cache file version");
        }

        _pointsPointer = new Pointer<SplinePoint>(_fileAccessor.Pointer.Address + offset);
        offset += Marshal.SizeOf<SplinePoint>() * _header.NumPoints;
        
        _junctionsPointer = new Pointer<SplineJunction>(_fileAccessor.Pointer.Address + offset);
        offset += Marshal.SizeOf<SplineJunction>() * _header.NumJunctions;
        
        _treePointsOwner = new Pointer<Vector3>(_fileAccessor.Pointer.Address + offset).ToMemoryOwner(_header.NumKdTreePoints);
        offset += Marshal.SizeOf<Vector3>() * _header.NumKdTreePoints;
        
        _treeNodesOwner = new Pointer<int>(_fileAccessor.Pointer.Address + offset).ToMemoryOwner(_header.NumKdTreePoints);
        offset += Marshal.SizeOf<int>() * _header.NumKdTreePoints;

        _lanesOffset = offset;
        
        _kdTree = new KDTree<int>(_treePointsOwner.Memory, _treeNodesOwner.Memory, _header.NumPoints);
        SlowestAiStates = new SlowestAiStates(_header.NumPoints);
    }

    /// <summary>
    /// Checks a cache file without mapping it: header version, the sizes of the fixed sections from the header's counts
    /// and the lanes section (each entry a count plus that many ids, ending exactly at the end of the file).
    /// Catches files left broken by an interrupted write of an older version, not deliberate corruption.
    /// </summary>
    public static bool TryValidateFile(string path, [NotNullWhen(false)] out string? reason)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = file.Length;
            int headerSize = Marshal.SizeOf<AiSplineHeader>();
            if (length < headerSize)
            {
                reason = $"file has {length} bytes, shorter than the header";
                return false;
            }

            Span<byte> headerBytes = stackalloc byte[headerSize];
            file.ReadExactly(headerBytes);
            var header = MemoryMarshal.Read<AiSplineHeader>(headerBytes);
            if (header.Version != SupportedVersion)
            {
                reason = $"version {header.Version}, expected {SupportedVersion}";
                return false;
            }

            if (header.NumPoints < 0 || header.NumJunctions < 0 || header.NumKdTreePoints < 0)
            {
                reason = "negative counts in the header";
                return false;
            }

            long lanesOffset = headerSize
                               + (long)Marshal.SizeOf<SplinePoint>() * header.NumPoints
                               + (long)Marshal.SizeOf<SplineJunction>() * header.NumJunctions
                               + (long)(Marshal.SizeOf<Vector3>() + sizeof(int)) * header.NumKdTreePoints;
            if (length < lanesOffset)
            {
                reason = $"file has {length} bytes, the header names {lanesOffset} before the lanes";
                return false;
            }

            if (header.NumPoints > 0 && length == lanesOffset)
            {
                reason = "lanes section missing";
                return false;
            }

            Span<byte> countBytes = stackalloc byte[sizeof(int)];
            long offset = lanesOffset;
            while (offset < length)
            {
                if (length - offset < sizeof(int))
                {
                    reason = "lanes section truncated";
                    return false;
                }

                file.Position = offset;
                file.ReadExactly(countBytes);
                int count = MemoryMarshal.Read<int>(countBytes);
                long next = offset + sizeof(int) + (long)count * sizeof(int);
                if (count < 0 || next > length)
                {
                    reason = "lanes section truncated";
                    return false;
                }

                offset = next;
            }

            reason = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ex.Message;
            return false;
        }
    }

    public ReadOnlySpan<int> GetLanes(int pointId)
    {
        if (pointId < 0) return [];
        var lanesId = Points[pointId].LanesId;
        if (lanesId < 0) return [];
        var offset = _fileAccessor.Pointer.Address + _lanesOffset + lanesId;
        var count = new Pointer<int>(offset).Value;
        return new Pointer<int>(offset + sizeof(int)).AsSpan(count);
    }
    
    public (int PointId, float DistanceSquared) WorldToSpline(Vector3 position)
    {
        var nearest = _kdTree.NearestNeighbor(position);
        if (nearest == null)
        {
            return (-1, float.PositiveInfinity);
        }

        float dist = Vector3.DistanceSquared(position, Points[nearest.Value.Item2].Position);
        return (nearest.Value.Item2, dist);
    }

    public int RandomLane(int pointId)
    {
        var lanes = GetLanes(pointId);
        return lanes[Random.Shared.Next(lanes.Length)];
    }

    public void Dispose()
    {
        _treeNodesOwner.Dispose();
        _treePointsOwner.Dispose();
        _fileAccessor.Dispose();
        _file.Dispose();
    }
}
