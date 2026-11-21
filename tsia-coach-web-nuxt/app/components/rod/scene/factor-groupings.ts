import { CuisenaireRodValues } from '../rod.types'
import type { FactorShape, RectangleFill, TrainPart } from './rod.scene.types'

export function factorShapes(total: number, includeLinear = false): FactorShape[] {
  if (!Number.isSafeInteger(total) || total < (includeLinear ? 1 : 4)) return []

  const shapes: FactorShape[] = []

  if (includeLinear) {
    for (let divisor = 1; divisor * divisor <= total; divisor++) {
      if (total % divisor !== 0) continue
      shapes.push({ rows: divisor, columns: total / divisor })
      if (divisor * divisor !== total) shapes.push({ rows: total / divisor, columns: divisor })
    }
  } else {
    for (const columns of Object.values(CuisenaireRodValues)) {
      if (columns < 2 || total % columns !== 0) continue
      const rows = total / columns
      if (rows >= 2) shapes.push({ rows, columns })
    }
  }

  return shapes.sort((a, b) =>
    Math.abs(a.rows - a.columns) -
      Math.abs(b.rows - b.columns) ||
    a.rows - b.rows,
  )
}

/**
 * Long rows (or columns) are trains of catalog rods, never unsupported rod
 * lengths. `columns` fills each column with vertical rods instead of each row
 * with horizontal ones.
 */
export function factorParts(shape: FactorShape, fill: RectangleFill = 'rows'): TrainPart[] {
  const parts: TrainPart[] = []
  const values = Object.values(CuisenaireRodValues).sort((a, b) => b - a)
  const byColumns = fill === 'columns'
  const lines = byColumns ? shape.columns : shape.rows
  for (let line = 0; line < lines; line++) {
    let remaining = byColumns ? shape.rows : shape.columns
    let cursor = 0
    for (const value of values) {
      while (remaining >= value) {
        parts.push(byColumns
          ? { value, orientation: 'vertical', offset: { x: line, y: cursor } }
          : { value, orientation: 'horizontal', offset: { x: cursor, y: line } })
        remaining -= value
        cursor += value
      }
    }
  }
  return parts
}
