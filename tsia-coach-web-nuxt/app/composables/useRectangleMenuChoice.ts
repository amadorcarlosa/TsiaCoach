import { computed } from 'vue'
import type { FactorShape, RectangleChoice } from '~/components/rod/scene/rod.scene.types'
import type { SceneMenuChoice } from '~/components/rod/scene/scene-menu.types'
import type { useRodScene } from './useRodScene'

const label = 'Create rectangle…'

/** "3 columns × 8 rows — 24 cells" */
export function rectangleShapeLabel(shape: FactorShape): string {
  const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`
  return `${plural(shape.columns, 'column')} × ${plural(shape.rows, 'row')} — ${shape.rows * shape.columns} cells`
}

/** "Rows of 3 (horizontal)" or "Columns of 8 (vertical)", from the rod each line holds. */
export function rectangleFillLabel(choice: Pick<RectangleChoice, 'shape' | 'fill' | 'matchesSelection'>): string {
  const text = choice.fill === 'columns'
    ? `Columns of ${choice.shape.rows} (vertical)`
    : `Rows of ${choice.shape.columns} (horizontal)`
  return choice.matchesSelection ? `${text} — matches selection` : text
}

const disabledReason = (choices: readonly RectangleChoice[], fallback: string) => {
  if (choices.some(choice => choice.result.allowed)) return undefined
  const blocked = choices.find(choice => !choice.result.allowed)
  return blocked && !blocked.result.allowed ? blocked.result.reason : fallback
}

/**
 * Combines the whole selection into one filled rectangle. Every legal factor
 * shape is offered, each with a choice of filling it by rows or by columns;
 * the fill that keeps the selection's rod orientation comes first. `prefer`
 * puts the board's target shapes first, marked suggested, rather than always
 * choosing the most square one.
 */
export function useRectangleMenuChoice(
  scene: ReturnType<typeof useRodScene>,
  prefer?: () => ((shape: FactorShape) => boolean) | undefined,
) {
  return computed<SceneMenuChoice>(() => {
    const ids = [...scene.selection.value]
    if (!ids.length) return { kind: 'submenu', label, children: [], disabledReason: 'Select rods first.' }
    const choices = scene.getRectangleChoices(ids, prefer?.())
    if (!choices.length) {
      const fallback = scene.check(ids, { type: 'make-rectangle', shape: { rows: 1, columns: 1 } })
      return {
        kind: 'submenu',
        label,
        children: [],
        disabledReason: fallback.allowed ? 'This selection cannot form a rectangle.' : fallback.reason,
      }
    }
    const byShape = new Map<string, RectangleChoice[]>()
    for (const choice of choices) {
      const key = `${choice.shape.rows}x${choice.shape.columns}`
      byShape.set(key, [...(byShape.get(key) ?? []), choice])
    }
    return {
      kind: 'submenu',
      label,
      children: [...byShape.values()].map((fills): SceneMenuChoice => {
        const { shape, suggested } = fills[0]!
        return {
          kind: 'submenu',
          label: `${rectangleShapeLabel(shape)}${suggested ? ' (suggested)' : ''}`,
          children: fills.map(choice => ({
            kind: 'action' as const,
            label: rectangleFillLabel(choice),
            action: { type: 'make-rectangle' as const, shape, fill: choice.fill },
          })),
          disabledReason: disabledReason(fills, 'No room for this rectangle.'),
        }
      }),
      disabledReason: disabledReason(choices, 'No rectangle fits here.'),
    }
  })
}
