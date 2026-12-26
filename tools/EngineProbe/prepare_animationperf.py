"""Compile the existing animation progress reads in the prepared cloud Mod."""


def apply(lab):
    path = lab / 'TABMP.Sim/SpriteAnim.cs'
    text = path.read_text(encoding='utf-8')

    def replace(old, new):
        nonlocal text
        if text.count(old) != 1:
            raise ValueError('Unexpected animation progress hook')
        text = text.replace(old, new)

    replace('using System.Linq;', 'using System.Linq;\nusing System.Linq.Expressions;')
    start = '_start = G.M("ZX.Components.CSprite::get_TimeAnimationStart");'
    replace(start, start + '''
		_readAnimation = CompileAnimation();
		if (_readAnimation != null) Log.Info("Sprite animation progress: compiled reader");''')
    marker = '/// <summary>The animation progress at the current game time:'
    replace(marker, '''private static Func<object, float> _readAnimation;

	// Only cache the call sites. The animation, time and start are live
	// game state. Preserve the original null checks and evaluation order.
	private static Func<object, float> CompileAnimation()
	{
		try
		{
			var args = _eval.GetParameters();
			if (_anim.IsStatic || _anim.FieldType != _eval.DeclaringType || _start.IsStatic ||
				_start.ReturnType != typeof(int) || _start.GetParameters().Length != 0 ||
				_eval.IsStatic || _eval.ReturnType != typeof(float) ||
				args.Length != 1 || args[0].ParameterType != typeof(int)) return null;
			var sprite = Expression.Parameter(typeof(object), "sprite");
			var anim = Expression.Variable(_anim.FieldType, "animation");
			var field = Expression.Field(Expression.Convert(sprite, _anim.DeclaringType), _anim);
			Expression<Func<int>> now = () => DXGame.Current.GameTimeInt;
			var start = Expression.Call(Expression.Convert(sprite, _start.DeclaringType), _start);
			// GOG uses a struct. Invoke on a local copy, just as GetValue
			// boxed a copy. Never pass a reference to the live sprite field.
			Expression progress = Expression.Call(anim, _eval, Expression.Subtract(now.Body, start));
			if (!anim.Type.IsValueType)
				progress = Expression.Condition(Expression.ReferenceEqual(anim, Expression.Constant(null, anim.Type)),
					Expression.Constant(0f), progress);
			var body = Expression.Block(new[] { anim }, Expression.Assign(anim, field), progress);
			return Expression.Lambda<Func<object, float>>(body, sprite).Compile();
		}
		catch (Exception)
		{
			// Unknown assembly layout or runtime without dynamic compilation.
			return null;
		}
	}

	''' + marker)
    replace('Reads++;', '''Reads++;
		if ((ReplayClock.Optimize || ReplayClock.SmoothSeat) && _readAnimation != null)
			return _readAnimation(sprite);''')
    path.write_text(text, encoding='utf-8')
