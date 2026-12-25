using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using DXVision;

namespace TABMP.Sim;

public static partial class Paths
{
	// Solve consults exactly these fields and uses insertion order to break ties.
	// Never retain callbacks, owners, or objects from a discarded scene.
	internal static DXWorldGrid.PathFindingRequest[] CaptureRoutes(out long bytes)
	{
		lock (_cache)
		{
			bytes = 0;
			var routes = new DXWorldGrid.PathFindingRequest[_cache.Count];
			int i = 0;
			foreach (var request in _cache)
				routes[i++] = CopyRoute(request, ref bytes);
			return routes;
		}
	}

	internal static void RestoreRoutes(DXWorldGrid.PathFindingRequest[] routes)
	{
		lock (_cache)
		{
			_cache.Clear();
			long bytes = 0;
			foreach (var request in routes) _cache.AddLast(CopyRoute(request, ref bytes));
		}
	}

	private static DXWorldGrid.PathFindingRequest CopyRoute(DXWorldGrid.PathFindingRequest request, ref long bytes)
	{
		var copy = new DXWorldGrid.PathFindingRequest(request.CellSize, request.Origin, request.Destiny,
			request.Mask, false, null, null, null, false);
		copy.Path = CopyPoints(request.Path, ref bytes);
		return copy;
	}

	private static T CopyPoints<T>(T path, ref long bytes)
	{
		if (!(path is IList source)) throw new InvalidDataException("Unsupported cached path");
		Type type = path.GetType();
		Type item = type.IsArray ? type.GetElementType() :
			type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;
		if (item == null || !item.IsValueType || !StateSync.IsPlain(item))
			throw new InvalidDataException("Cached path contains scene references");
		bytes += 256L + 32L * source.Count;
		if (path is Array array) return (T)(object)array.Clone();
		var clone = (IList)Activator.CreateInstance(type);
		foreach (object value in source) clone.Add(value);
		return (T)clone;
	}
}
