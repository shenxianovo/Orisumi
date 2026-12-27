package dev.orisumi

import android.content.Context
import android.graphics.BitmapShader
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.ColorFilter
import android.graphics.LinearGradient
import android.graphics.Matrix
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.Rect
import android.graphics.Shader
import android.graphics.Typeface
import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.StateListDrawable
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityNodeInfo.AccessibilityAction
import android.widget.LinearLayout
import android.widget.TextView

// The few pieces every part of the screen is put together from.

internal val Context.side get() = Shell.look.side(this)
internal fun Context.dp(value: Float) = value * resources.displayMetrics.density
internal fun Context.dp(value: Int) = Math.round(value * resources.displayMetrics.density)

/** Text grows with the person's setting. [fixed] is for the big numbers, which already are. */
internal fun Context.text(words: CharSequence = "", size: Float = 14f, paint: Int = side.ink, face: Typeface = Shell.plain, fixed: Boolean = false) =
    TextView(this).apply {
        text = words
        typeface = face
        setTextColor(paint)
        setTextSize(if (fixed) TypedValue.COMPLEX_UNIT_DIP else TypedValue.COMPLEX_UNIT_SP, size)
        includeFontPadding = false
        textLocale = Shell.locale
        fontFeatureSettings = "tnum"
        if (face == Shell.wide) letterSpacing = -0.02f
    }

/** Text of more than a line. The lines stand 1.6 sizes apart in every language: Archivo's own are 1.088 high, the system's Chinese and Japanese higher. */
internal fun Context.prose(words: CharSequence = "", size: Float = 13f) = text(words, size, side.muted).apply {
    isFallbackLineSpacing = false
    setLineSpacing(0f, 1.6f / 1.088f)
}

internal fun Context.column(vararg children: View) = LinearLayout(this).apply {
    orientation = LinearLayout.VERTICAL
    children.forEach(::addView)
}

internal fun Context.row(vararg children: View) = LinearLayout(this).apply {
    gravity = Gravity.CENTER_VERTICAL
    isBaselineAligned = false
    children.forEach(::addView)
}

/** Places a view: its size, its share of what is left, and the room before and above it. */
internal fun <V : View> V.at(width: Int = WRAP_CONTENT, height: Int = WRAP_CONTENT, weight: Float = 0f, start: Int = 0, top: Int = 0, end: Int = 0) = apply {
    layoutParams = LinearLayout.LayoutParams(width, height, weight).apply {
        marginStart = context.dp(start)
        topMargin = context.dp(top)
        marginEnd = context.dp(end)
    }
}

internal fun <V : View> V.wide(top: Int = 0) = at(width = MATCH_PARENT, top = top)

internal fun View.show(visible: Boolean) {
    visibility = if (visible) View.VISIBLE else View.GONE
}

/** What is wrong, in the opposite paint. */
internal fun Context.plate(words: String = "", size: Float = 13f) = text(words, size, side.ground, Shell.bold).apply {
    setBackgroundColor(side.ink)
    setPadding(dp(8), dp(4), dp(8), dp(4))
}

internal val Look.Side.ground get() = if (ink.isBright) Shell.look.inkOnPaint else WHITE

/** A button. The [first] of several is filled. */
internal fun Context.act(words: String = "", first: Boolean = false, onTap: () -> Unit = {}) = text(words, 14f, face = Shell.bold).apply {
    gravity = Gravity.CENTER
    minHeight = dp(44)
    setPadding(dp(16), dp(10), dp(16), dp(10))
    maxLines = 1
    first(first)
    accessibleAs(android.widget.Button::class.java.name)
    setOnClickListener { onTap() }
}

internal fun TextView.first(first: Boolean) {
    val side = context.side
    setTextColor(if (first) side.ground else side.ink)
    background = pressable(if (first) side.ink else 0, if (first) side.ink.faded(0.8f) else side.belt.faded(3f), if (first) 0 else side.edge)
}

internal fun Context.pressable(rest: Int, pressed: Int, edge: Int = 0): Drawable {
    fun plain(fill: Int) = GradientDrawable().apply {
        setColor(fill)
        if (edge != 0) setStroke(dp(1), edge)
    }
    return StateListDrawable().apply {
        addState(intArrayOf(android.R.attr.state_pressed), plain(pressed))
        addState(intArrayOf(android.R.attr.state_focused), plain(pressed))
        addState(intArrayOf(), plain(rest))
    }
}

internal fun View.pressable(rest: Int, pressed: Int, edge: Int = 0) = context.pressable(rest, pressed, edge)

/** [act] says what a tap does, where the name of the view doesn't. */
internal fun View.accessibleAs(name: String, act: (() -> String)? = null) {
    accessibilityDelegate = object : View.AccessibilityDelegate() {
        override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
            super.onInitializeAccessibilityNodeInfo(host, info)
            info.className = name
            if (act != null) info.addAction(AccessibilityAction(AccessibilityAction.ACTION_CLICK.id, act()))
        }
    }
}

/** A number with its unit under what it counts. */
internal class Figure(context: Context, name: String) : LinearLayout(context) {
    private val number = context.text(size = 23f, face = Shell.wide, fixed = true)
    private val unit = context.text(size = 12f, paint = context.side.muted)

    init {
        orientation = VERTICAL
        addView(context.text(name, 12f, context.side.muted).at())
        addView(LinearLayout(context).apply {
            addView(number)
            addView(unit.at(start = 3))
        }.at(top = 4))
    }

    fun set(value: Pair<String, String>) {
        number.text = value.first
        unit.text = value.second
        contentDescription = "${(getChildAt(0) as TextView).text} ${value.first} ${value.second}"
    }
}

/** Figures in columns of one width, so they stay in place from day to day. One too long for its column moves the next. */
internal class Figures(context: Context, vararg all: Figure) : LinearLayout(context) {
    init {
        all.forEach { addView(it.apply { setPadding(0, 0, context.dp(8), 0) }) }
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val column = MeasureSpec.getSize(widthMeasureSpec) / childCount
        for (index in 0 until childCount) getChildAt(index).let { if (it.minimumWidth != column) it.minimumWidth = column }
        super.onMeasure(widthMeasureSpec, heightMeasureSpec)
    }
}

/** The floor everything stands on: lighter far away, with a grid of dots. */
internal class Floor(context: Context) : Drawable() {
    private val side = context.side
    private val ground = Paint()
    private val dots = Paint()

    init {
        val step = context.dp(22)
        val tile = Bitmap.createBitmap(step, step, Bitmap.Config.ARGB_8888)
        Canvas(tile).drawCircle(step / 2f, step / 2f, context.dp(1f), Paint(Paint.ANTI_ALIAS_FLAG).apply { color = side.speck })
        dots.shader = BitmapShader(tile, Shader.TileMode.REPEAT, Shader.TileMode.REPEAT)
    }

    override fun onBoundsChange(bounds: Rect) {
        ground.shader = LinearGradient(0f, 0f, bounds.width() * 0.34f, bounds.height() * 0.94f, side.far, side.near, Shader.TileMode.CLAMP)
    }

    override fun draw(canvas: Canvas) {
        canvas.drawRect(bounds, ground)
        canvas.drawRect(bounds, dots)
    }

    override fun setAlpha(alpha: Int) {}
    override fun setColorFilter(filter: ColorFilter?) {}
    @Deprecated("Deprecated in Java") override fun getOpacity() = PixelFormat.OPAQUE
}

/** Diagonal lines, where something broke off. */
internal fun Context.hatching(paint: Int): Paint {
    val step = dp(6)
    val tile = Bitmap.createBitmap(step, step, Bitmap.Config.ARGB_8888)
    Canvas(tile).drawRect(0f, 0f, step * 0.3f, step.toFloat(), Paint().apply { color = paint })
    return Paint().apply {
        shader = BitmapShader(tile, Shader.TileMode.REPEAT, Shader.TileMode.REPEAT).apply { setLocalMatrix(Matrix().apply { setRotate(45f) }) }
        isFilterBitmap = true
    }
}
