package com.entitysystems.dyson.remote.a2ui

import java.math.BigDecimal
import java.math.MathContext
import java.math.RoundingMode
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.OffsetDateTime
import java.time.format.DateTimeFormatter

/**
 * Port of the engine's `DysonA2uiFormat`: number, currency (en-US "$1,234.50"), percent, compact (1.2k, 3.4M, 5.6B) and date
 * (yyyy-MM-dd). Invariant formatting only; never throws. Shared fixture: `a2ui-binding-cases.json`.
 */
object A2uiFormat {
    /** Unknown formats and null fall back to "number". Non-finite values give "". */
    fun number(value: Double, format: String?, unit: String? = null): String {
        if (!value.isFinite()) return ""
        val text = when (format) {
            "currency" -> currency(value)
            "percent" -> round(value) + "%"
            "compact" -> compact(value)
            else -> round(value, grouping = true)
        }
        return if (unit.isNullOrEmpty() || format == "currency" || format == "percent") text else "$text $unit"
    }

    /** "$1,234.50" / "-$1,234.50" (N2 of the absolute value: exact decimal expansion, half away from zero). */
    fun currency(value: Double): String {
        val grouped = group(BigDecimal(Math.abs(value)).setScale(2, RoundingMode.HALF_UP).toPlainString())
        return (if (value < 0) "-$" else "$") + grouped
    }

    /** 1234 -> 1.2k, 3400000 -> 3.4M. Below 1000 the number is kept (up to 2 decimals). */
    fun compact(value: Double): String {
        val abs = Math.abs(value)
        val sign = if (value < 0) "-" else ""
        for ((divisor, suffix) in STEPS) {
            if (abs >= divisor) return sign + custom(abs / divisor, 1, grouping = false) + suffix
        }
        return round(value)
    }

    /**
     * ISO 8601 date or date-time -> yyyy-MM-dd (the date as written, no time-zone shift); anything unparsable is returned as given.
     * ponytail: ISO forms only (the engine's DateTimeOffset.TryParse also takes culture-style dates); upgrade path: more patterns.
     */
    fun date(iso: String?): String {
        if (iso.isNullOrBlank()) return ""
        val s = iso.trim().let { if (SPACE_SEPARATED.containsMatchIn(it)) it.replaceFirst(' ', 'T') else it }
        val parsed = runCatching { OffsetDateTime.parse(s).toLocalDate() }.getOrNull()
            ?: runCatching { LocalDateTime.parse(s).toLocalDate() }.getOrNull()
            ?: runCatching { LocalDate.parse(s) }.getOrNull()
        return parsed?.format(DateTimeFormatter.ISO_LOCAL_DATE) ?: iso
    }

    private val STEPS = listOf(1e12 to "T", 1e9 to "B", 1e6 to "M", 1e3 to "k")
    private val SPACE_SEPARATED = Regex("""^\d{4}-\d{2}-\d{2} """)

    private fun round(value: Double, grouping: Boolean = false) = custom(value, 2, grouping)

    /**
     * .NET custom format "0.##" / "#,##0.##" / "0.#": the double is cut to 15 significant digits first, then rounded half away from
     * zero at [decimals]; trailing zeros drop; a value that rounds to zero prints without a sign.
     */
    private fun custom(value: Double, decimals: Int, grouping: Boolean): String {
        val bd = BigDecimal(value).round(MathContext(15, RoundingMode.HALF_UP)).setScale(decimals, RoundingMode.HALF_UP)
        if (bd.signum() == 0) return "0"
        val plain = bd.abs().stripTrailingZeros().toPlainString()
        return (if (bd.signum() < 0) "-" else "") + if (grouping) group(plain) else plain
    }

    private fun group(plain: String): String {
        val dot = plain.indexOf('.')
        val int = if (dot < 0) plain else plain.substring(0, dot)
        val rest = if (dot < 0) "" else plain.substring(dot)
        val sb = StringBuilder()
        int.forEachIndexed { i, c ->
            if (i > 0 && (int.length - i) % 3 == 0) sb.append(',')
            sb.append(c)
        }
        return sb.toString() + rest
    }
}
