"""Reduce temporary allocations when the cloud build captures an opening."""


def apply(lab):
    sync = lab / 'TABMP.Sim/StateSync.cs'
    deep = lab / 'TABMP.Sim/DeepState.cs'

    def replace(source, old, new):
        if source.count(old) != 1:
            raise ValueError('Unexpected snapshot writer or behaviour field layout')
        return source.replace(old, new)

    # Each worker owns its entity's stream. Keep the original little-endian
    # length prefix, using the actual encoded byte count even for chars.
    capture = replace(sync.read_text(encoding='utf-8'), '''using (MemoryStream valueStream = new MemoryStream())
						{
							using (BinaryWriter valueWriter = new BinaryWriter(valueStream))
							{
								Write(valueWriter, fieldInfo.FieldType, value);
								valueWriter.Flush();
								binaryWriter2.Write((int)valueStream.Length);
								binaryWriter2.Write(valueStream.ToArray());
							}
						}''', '''long lengthAt = memoryStream2.Position;
						binaryWriter2.Write(0);
						Write(binaryWriter2, fieldInfo.FieldType, value);
						long valueEnd = memoryStream2.Position;
						memoryStream2.Position = lengthAt;
						binaryWriter2.Write(checked((int)(valueEnd - lengthAt - sizeof(int))));
						memoryStream2.Position = valueEnd;''')
    capture = replace(capture, 'bw.Write(memoryStream2.ToArray());',
                      'bw.Write(memoryStream2.GetBuffer(), 0, checked((int)memoryStream2.Length));')

    # Limit early rejection to top-level fields of the room's private copy.
    capture = replace(capture, 'array = DeepState.Bytes(fieldInfo.GetValue(obj));',
                      'array = CloudSnapshot.Field(fieldInfo.GetValue(obj));')

    # Both readers and writers only enumerate these arrays. Keep the original
    # field selection and ordering, caching only metadata, never entity state.
    fields = replace(deep.read_text(encoding='utf-8'), 'private static FieldInfo[] BehaviourFields(Type t)',
                     '''private static FieldInfo[] BehaviourFields(Type t)
	{
		if (_behaviourFields.TryGetValue(t, out var fields)) return fields;
		return _behaviourFields.GetOrAdd(t, SelectBehaviourFields(t));
	}

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _behaviourFields =
		new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]>();

	private static FieldInfo[] SelectBehaviourFields(Type t)''')

    sync.write_text(capture, encoding='utf-8')
    deep.write_text(fields, encoding='utf-8')
