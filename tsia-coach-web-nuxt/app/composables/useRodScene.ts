import { validateSnapshot } from '~/components/rod/scene/validate-snapshot'
import { readonly, ref } from 'vue'
import type { Point } from '~/components/grid/gridPointer'
import type {
    AddendChoice,
    AreaGroupingChoice,
    FactorChoice,
    FactorShape,
    RectangleChoice,
    RectangleFill,
    RodTrain,
    SceneAction,
    SceneApplyResult,
    ScenePolicy,
    SceneResult
} from '~/components/rod/scene/rod.scene.types'
import { layeredRoleOf, validateScene } from '~/components/rod/scene/rod-scene.placement'
import { signedAddendPairs } from '~/components/rod/scene/addend-groupings'
import {
    applyZeroPairPlan,
    planZeroPair,
    zeroPairBaseline,
    zeroPairReasons,
    type ZeroPairResult,
} from '~/components/rod/scene/zero-pair-cancellation'
import {
    MIXED_SIGN_REGROUP_REASON,
    isRodSign,
    signField,
    trainMagnitude,
    trainSignKind,
    trainSignedTotal,
    trainUniformSign,
} from '~/components/rod/scene/rod-arithmetic'
import { factorParts, factorShapes } from '~/components/rod/scene/factor-groupings'
import {
    areaGroupParts,
    areaGroupReading,
    areaGroupReadings,
    areaGroupingOf,
    tiledRectangle,
} from '~/components/tabla/area-grouping'
import type { SceneSnapshot } from '~/components/rod/scene/scene-snapshot'
import { regionAt, trainFitsRegion } from '~/components/rod/scene/scene-regions'
import { trainOrientation } from '~/components/rod/scene/train-orientation'
import { trainShape } from '~/components/rod/scene/train-shape'
import { copyScene } from '~/components/rod/scene/scene-snapshot'
import {
    areaGroupTrains,
    combineTrains,
    planRectangle,
    rectangleOnes,
    rectangleShapes,
    selectionFill,
    transposeRectangle,
} from '~/components/rod/scene/rectangle-operations'
import { contains, partFootprint, trainBounds, trainFootprints } from '~/components/rod/scene/part-footprint'
import { offsetsByDistance, onBoardRange } from '~/components/grid/nearest-offsets'
import {
    createTurnMemory,
    edgeShift,
    settleTurn,
    shifted,
    type TurnedPiece,
} from '~/components/grid/rotation-fit'
import {
    makeLinearTrain,
    orientTrain,
    regroupTrainToAddends,
    regroupTrainToOnes,
    releaseTrain,
} from '~/components/rod/scene/linear-train-operations'


/** The first region that wholly contains a train, if any. */
const homeRegion = (policy: ScenePolicy, train: RodTrain) =>
    policy.regions?.find(region => trainFitsRegion(train, region))

type Turn = { id: string; inverse: string; shift: Point }

type Candidate =
    | { allowed: true; trains: RodTrain[]; turns?: Turn[] }
    | { allowed: false; reason: string }

/** Identifies a train's exact placement, for the turn memory. */
const trainState = (train: RodTrain) => JSON.stringify([train.anchor, train.parts])

export function useRodScene(policy: ScenePolicy) {
    const trains = ref<RodTrain[]>([])
    const selection = ref<Set<string>>(new Set())
    const message = ref('')
    const turnMemory = createTurnMemory()
    let nextId = 1

    function reject(reason: string): Candidate {
        return { allowed: false, reason }
    }

    function validate(candidate: RodTrain[]): Candidate {
        const result = validateScene(candidate, policy)

        return result.allowed
            ? { allowed: true, trains: candidate }
            : result
    }

    const layeredActive = () => policy.layeredRoles?.enabled() === true

    /** The role a train plays now: its layered role, else its stored one. */
    function effectiveRole(train: RodTrain) {
        return layeredRoleOf(train, policy) ?? train.materialRole ?? null
    }

    function buildReplacement(source: SceneSnapshot): Candidate {
        if (!policy.editable()) {
            return reject('Editing is unavailable.')
        }

        return validateSnapshot(source, policy)
    }

    function checkReplacement(source: SceneSnapshot): SceneResult {
        const result = buildReplacement(source)

        return result.allowed
            ? { allowed: true }
            : result
    }

    /**
     * Authoring hydration boundary.
     * Interactive edits continue to use apply().
     * Call through replaceScene() in the interaction composable.
     */
    function replace(source: SceneSnapshot): SceneResult {
        const result = buildReplacement(source)

        if (!result.allowed) return result

        trains.value = result.trains
        selection.value = new Set()
        message.value = ''

        return { allowed: true }
    }

    const protectedReason = 'That rod is outside the conversion and cannot change now.'

    /**
     * Every action passes this boundary. Protected trains may not be targeted,
     * and must come out of any candidate exactly as they went in, so a planner
     * or transform cannot move, regroup or remove them indirectly.
     */
    function build(
        ids: readonly string[],
        action: SceneAction,
    ): Candidate {
        const locked = policy.protectedIds?.()
        if (!locked?.size) return buildAction(ids, action)
        if (ids.some(id => locked.has(id))) return reject(protectedReason)
        const result = buildAction(ids, action)
        if (!result.allowed) return result
        const before = new Map(trains.value.filter(train => locked.has(train.id))
            .map(train => [train.id, JSON.stringify(copyScene([train]))]))
        const after = new Map(result.trains.filter(train => locked.has(train.id))
            .map(train => [train.id, JSON.stringify(copyScene([train]))]))
        for (const [id, state] of before) {
            if (after.get(id) !== state) return reject(protectedReason)
        }
        return result
    }

    function buildAction(
        ids: readonly string[],
        action: SceneAction,
    ): Candidate {
        if (!policy.editable()) {
            return reject('Editing is unavailable in portrait preview.')
        }

        // Never mutate the current scene while preparing an action.
        const current: RodTrain[] = trains.value.map(train => ({
            ...train,
            anchor: { ...train.anchor },
            parts: train.parts.map(part => ({
                ...part,
                offset: { ...part.offset },
            })),
        }))

        if (action.type === 'create') {
            if (action.materialRole !== undefined && !layeredActive()) {
                return reject('Material roles are available in fraction multiplication.')
            }

            // The tray's sign is untrusted input: only 1 and -1, and -1 only
            // where the board opted in. Hiding the toggle is not validation.
            if (action.sign !== undefined && !isRodSign(action.sign)) {
                return reject('Rod signs must be 1 or -1.')
            }
            if (action.sign === -1 && !policy.allowNegativeRods) {
                return reject('This board accepts positive rods only.')
            }
            const sign = signField(action.sign ?? 1)
            const rodName = `${action.sign === -1 ? 'negative ' : ''}${action.value}-rod`

            // Creation intent travels with the train; it is never inferred later.
            const role = action.materialRole
                ? { materialRole: action.materialRole }
                : {}

            if (action.regionId !== undefined) {
                if (action.row !== undefined) {
                    return reject('Choose a region or a row, not both.')
                }
                const region = policy.regions?.find(item => item.id === action.regionId)
                if (!region) return reject('Choose an available region.')
                const orientation = region.orientations[0]
                if (!orientation) return reject('This region does not accept rods.')

                for (let y = region.y; y < region.y + region.depth; y++) {
                    for (let x = region.x; x < region.x + region.width; x++) {
                        const train: RodTrain = {
                            id: '', anchor: { x, y },
                            parts: [{ value: action.value, ...sign, offset: { x: 0, y: 0 }, orientation }],
                            ...role,
                        }
                        if (!trainFitsRegion(train, region)) continue
                        const result = validate([...current, train])
                        if (result.allowed) return result
                    }
                }
                return reject(`No room for a ${rodName} in this region.`)
            }

            const requestedRow = action.row

            if (
                requestedRow !== undefined &&
                (
                    !Number.isInteger(requestedRow) ||
                    !policy.spawnRows.includes(requestedRow)
                )
            ) {
                return reject('Choose an available track.')
            }

            const candidateRows =
                requestedRow === undefined
                    ? policy.spawnRows
                    : [requestedRow]

            for (const y of candidateRows) {
                for (let x = 0; x < policy.columns; x++) {
                    const result = validate([
                        ...current,
                        {
                            id: '', // Assigned only after successful validation.
                            anchor: { x, y },
                            parts: [{
                                value: action.value,
                                ...sign,
                                offset: { x: 0, y: 0 },
                                orientation: 'horizontal',
                            }],
                            ...role,
                        },
                    ])

                    if (result.allowed) return result
                }
            }

            return reject(`No room for a ${rodName}.`)
        }

        const selectedIds = new Set(ids)
        const selected = current.filter(train =>
            selectedIds.has(train.id),
        )

        if (
            selectedIds.size === 0 ||
            selected.length !== selectedIds.size
        ) {
            return reject('Select existing trains first.')
        }

        switch (action.type) {
            case 'delete':
                return validate(
                    current.filter(train => !selectedIds.has(train.id)),
                )

            case 'move':
                for (const train of selected) {
                    train.anchor.x += action.delta.x
                    train.anchor.y += action.delta.y
                }
                return validate(current)

            case 'set-orientation': {
                if (!policy.allowOrientation) {
                    return reject('This scene does not allow orientation changes.')
                }

                const turned: (TurnedPiece & { inverse: string })[] = []
                // How far the turned trains may move together and stay in their areas.
                const room = { minX: -Infinity, maxX: Infinity, minY: -Infinity, maxY: Infinity }

                for (const train of selected) {
                    // A filled rectangle turns as a whole: rows become columns.
                    const rectangle = policy.allowRectangles && action.orientation !== 'tower' &&
                        trainShape(train) === 'rectangle'
                        ? transposeRectangle(train, action.orientation)
                        : null
                    const transformed = rectangle
                        ? { allowed: true as const, value: rectangle }
                        : orientTrain(train, action.orientation, policy)
                    if (!transformed.allowed) return transformed

                    // Slide back inside the region the train started in, or
                    // the board when the scene has no regions.
                    const region = policy.regions && regionAt(policy.regions, train.anchor)
                    const bounds = region ?? { x: 0, y: 0, width: policy.columns, depth: policy.rows }
                    const box = trainBounds(transformed.value)
                    const edge = edgeShift(box, bounds)
                    if (!edge) return reject('Cannot change orientation. The train does not fit in its area.')
                    room.minX = Math.max(room.minX, bounds.x - (box.x + edge.x))
                    room.maxX = Math.min(room.maxX, bounds.x + bounds.width - (box.x + edge.x + box.width))
                    room.minY = Math.max(room.minY, bounds.y - (box.y + edge.y))
                    room.maxY = Math.min(room.maxY, bounds.y + bounds.depth - (box.y + edge.y + box.depth))

                    turned.push({
                        id: train.id,
                        edge,
                        back: turnMemory.returnShift(train.id, trainState(train), action.orientation),
                        inverse: trainOrientation(train) ?? '',
                    })
                    train.anchor = transformed.value.anchor
                    train.parts = transformed.value.parts
                }

                // Validate all transformed destinations together. A blocked
                // spot moves the turned trains to the nearest free one.
                const { result, shifts } = settleTurn(turned, shifts => validate(
                    current.map(train => shifts.has(train.id)
                        ? { ...train, anchor: shifted(train.anchor, shifts.get(train.id)) }
                        : train),
                ), offsetsByDistance(room))

                return result.allowed
                    ? {
                        ...result,
                        turns: turned.map(turn => ({
                            id: turn.id,
                            inverse: turn.inverse,
                            shift: shifts.get(turn.id)!,
                        })),
                    }
                    : reject(`Cannot change orientation. ${result.reason}`)
            }

            case 'clone': {
                // Search nearby offsets first. One shared offset preserves
                // the selected trains' positions relative to each other.
                // Only offsets that keep the copy on the board are tried.
                const offsets = offsetsByDistance(onBoardRange(
                    selected.flatMap(trainFootprints),
                    policy.columns,
                    policy.rows,
                ))

                const homes = selected.map(train => homeRegion(policy, train))

                for (const offset of offsets) {
                    const copies = selected.map(train => ({
                        ...train,
                        id: '',
                        anchor: {
                            x: train.anchor.x + offset.x,
                            y: train.anchor.y + offset.y,
                        },
                        parts: train.parts.map(part => ({
                            ...part,
                            offset: { ...part.offset },
                        })),
                    }))

                    // A copy stays in the group its original belongs to.
                    if (policy.regionBoundEdits && copies.some((copy, index) =>
                        homes[index] && !trainFitsRegion(copy, homes[index]))) continue

                    const result = validate([...current, ...copies])
                    if (result.allowed) return result
                }

                return reject('No room to clone the selection.')
            }

            case 'set-material-role': {
                if (!layeredActive()) {
                    return reject('Material roles are available in fraction multiplication.')
                }

                // The only way a role changes; moving a piece never does this.
                for (const train of selected) {
                    train.materialRole = action.materialRole
                }

                return validate(current)
            }

            case 'make-train': {
                if (policy.regionBoundEdits &&
                    new Set(selected.map(train => homeRegion(policy, train)?.id)).size > 1) {
                    return reject('Select rods from one group.')
                }

                if (new Set(selected.map(effectiveRole)).size > 1) {
                    return reject(
                        'Select material of one kind: denominator tiles and numerator rods cannot join one train.',
                    )
                }

                const combined = makeLinearTrain(selected)
                if (!combined.allowed) return combined

                const storedRole = selected[0]!.materialRole
                if (storedRole && selected.every(train => train.materialRole === storedRole)) {
                    combined.value.materialRole = storedRole
                }

                return validate([
                    ...current.filter(train => !selectedIds.has(train.id)),
                    combined.value,
                ])
            }
            case 'make-rectangle': {
                if (!policy.allowRectangles) {
                    return reject('This board does not offer rectangles.')
                }
                const homes = selected.map(train => homeRegion(policy, train))
                if (policy.regions && (homes.some(home => !home) || new Set(homes.map(home => home!.id)).size > 1)) {
                    return reject('Select rods from one area.')
                }
                const home = homes[0]
                const bounds = home ?? { x: 0, y: 0, width: policy.columns, depth: policy.rows }
                const fixed = current.filter(train => !selectedIds.has(train.id))
                const planned = planRectangle(selected, action.shape, bounds, train =>
                    (!home || trainFitsRegion(train, home)) && validateScene([...fixed, train], policy).allowed, action.fill)
                if (!planned.allowed) return planned
                return validate([...fixed, planned.value])
            }

            case 'regroup-ones': {
                for (const train of selected) {
                    // A filled rectangle becomes unit cells in place.
                    const ones = policy.allowRectangles && trainShape(train) === 'rectangle'
                        ? rectangleOnes(train)
                        : null
                    if (ones) {
                        if (trainSignKind(train) !== 'positive') return reject('Rectangles are available for positive rods only.')
                        train.parts = ones
                        continue
                    }
                    const regrouped = regroupTrainToOnes(train)
                    if (!regrouped.allowed) return regrouped

                    train.parts = regrouped.value.parts
                }

                return validate(current)
            }

            case 'regroup-addends': {
                const addends: RodTrain[] = []
                for (const train of selected) {
                    const regrouped = regroupTrainToAddends(train, action.pair)
                    if (!regrouped.allowed) return regrouped
                    addends.push(...regrouped.value)
                }
                return validate([
                    ...current.filter(train => !selectedIds.has(train.id)),
                    ...addends,
                ])
            }

            case 'regroup-factors': {
                if (!policy.allowFactors) {
                    return reject('Factor arrangements are available in Array.')
                }

                const homes = selected.map(train => homeRegion(policy, train))

                for (const train of selected) {
                    if (!train.parts.length) {
                        return reject('This train has no parts.')
                    }

                    if (train.parts.some(part => part.orientation === 'tower')) {
                        return reject(
                            'Lay the tower horizontally or vertically before decomposing.',
                        )
                    }

                    // Arranged by magnitude: -14 can show 2 rows of negative 7.
                    const sign = trainUniformSign(train)
                    if (sign === undefined) return reject(MIXED_SIGN_REGROUP_REASON)

                    const total = trainMagnitude(train)

                    const candidates = factorShapes(total, policy.regionBoundEdits)
                    const requested = action.shape

                    const shape = requested
                        ? candidates.find(candidate =>
                            candidate.rows === requested.rows &&
                            candidate.columns === requested.columns,
                        )
                        : candidates[0]

                    if (!shape) {
                        return reject(
                            requested
                                ? 'Choose a supported factor arrangement for this value.'
                                : `Value ${total} has no supported factor arrangement with both factors greater than one.`,
                        )
                    }

                    train.parts = factorParts(shape).map(part => ({ ...part, ...signField(sign) }))
                }

                if (policy.regionBoundEdits) {
                    for (const [index, train] of selected.entries()) {
                        const region = homes[index]
                        const bounds = trainBounds(train)
                        const shape = `Groups of ${bounds.width}`
                        if (!region) return reject('Select a train entirely inside one compatible region.')
                        if (
                            !train.parts.every(part => region.orientations.includes(part.orientation)) ||
                            bounds.width > region.width
                        ) {
                            return reject(
                                `${shape} cannot fit in this region. ` +
                                `Each group requires at least ${bounds.width} uninterrupted columns.`,
                            )
                        }
                    }

                    // Remove every selected source before searching; reserve each
                    // replacement, backtracking if it blocks a later selection.
                    const fixed = current.filter(train => !selectedIds.has(train.id))
                    const placed: RodTrain[] = []
                    function place(index: number): boolean {
                        if (index === selected.length) return validateScene([...fixed, ...placed], policy).allowed
                        const train = selected[index]!
                        const region = homes[index]!
                        const bounds = trainBounds(train)
                        const offsets = offsetsByDistance({
                            minX: region.x - bounds.x,
                            maxX: region.x + region.width - bounds.x - bounds.width,
                            minY: region.y - bounds.y,
                            maxY: region.y + region.depth - bounds.y - bounds.depth,
                        })
                        function* candidates() {
                            yield { x: 0, y: 0 }
                            yield* offsets
                        }
                        for (const offset of candidates()) {
                            const candidate = {
                                ...train,
                                anchor: { x: train.anchor.x + offset.x, y: train.anchor.y + offset.y },
                            }
                            if (!trainFitsRegion(candidate, region)) continue
                            if (!validateScene([...fixed, ...placed, candidate], policy).allowed) continue
                            placed.push(candidate)
                            if (place(index + 1)) return true
                            placed.pop()
                        }
                        return false
                    }

                    if (!place(0)) {
                        // A factor describes equal groups, not a requirement to
                        // stack them into one rectangle. Keep each row intact.
                        const groups = selected.flatMap((train, sourceIndex) =>
                            [...new Set(train.parts.map(part => part.offset.y))].map(row => ({
                                sourceIndex,
                                train: {
                                    ...train,
                                    anchor: { ...train.anchor },
                                    parts: train.parts.filter(part => part.offset.y === row)
                                        .map(part => ({ ...part, offset: { x: part.offset.x, y: 0 } })),
                                },
                            })))
                        const distributed: RodTrain[] = []
                        function distribute(index: number): boolean {
                            if (index === groups.length) return true
                            const group = groups[index]!
                            const train = group.train
                            const region = homes[group.sourceIndex]!
                            const bounds = trainBounds(train)
                            function* offsets() {
                                yield { x: 0, y: 0 }
                                yield* offsetsByDistance({
                                    minX: region.x - bounds.x,
                                    maxX: region.x + region.width - bounds.x - bounds.width,
                                    minY: region.y - bounds.y,
                                    maxY: region.y + region.depth - bounds.y - bounds.depth,
                                })
                            }
                            for (const offset of offsets()) {
                                const candidate = {
                                    ...train,
                                    anchor: { x: train.anchor.x + offset.x, y: train.anchor.y + offset.y },
                                }
                                if (!trainFitsRegion(candidate, region)) continue
                                if (!validateScene([...fixed, ...distributed, candidate], policy).allowed) continue
                                distributed.push(candidate)
                                if (distribute(index + 1)) return true
                                distributed.pop()
                            }
                            return false
                        }
                        if (!distribute(0)) {
                            return reject('Cannot break into these factor groups. No collision-free placement exists for all groups within their original regions.')
                        }
                        for (const [sourceIndex, train] of selected.entries()) {
                            const pieces = distributed.filter((_, index) => groups[index]!.sourceIndex === sourceIndex)
                            const anchor = {
                                x: Math.min(...pieces.map(piece => piece.anchor.x)),
                                y: Math.min(...pieces.map(piece => piece.anchor.y)),
                            }
                            placed.push({
                                ...train, anchor,
                                parts: pieces.flatMap(piece => piece.parts.map(part => ({
                                    ...part,
                                    offset: {
                                        x: piece.anchor.x + part.offset.x - anchor.x,
                                        y: piece.anchor.y + part.offset.y - anchor.y,
                                    },
                                }))),
                            })
                        }
                    }
                    const replacements = new Map(placed.map(train => [train.id, train]))
                    return validate(current.map(train => replacements.get(train.id) ?? train))
                }

                const result = validate(current)

                return result.allowed
                    ? result
                    : reject(`Cannot arrange these factors. ${result.reason}`)
            }

            case 'regroup-area': {
                if (!policy.allowAreaRegroup) {
                    return reject('This board does not offer area grouping.')
                }

                // Boards with rectangles also group several rods that
                // together fill a rectangle exactly, as one new object.
                const combined = selected.length > 1 && policy.allowRectangles
                    ? combineTrains(selected)
                    : null
                if (selected.length !== 1 && !combined) {
                    return reject(
                        'Select one filled rectangle to regroup its area.',
                    )
                }

                const train = combined ?? selected[0]!
                const rest = current.filter(item => !selectedIds.has(item.id))

                // Area grouping has no signed meaning defined yet.
                if (trainSignKind(train) !== 'positive') {
                    return reject('Area grouping is available for positive rods only.')
                }

                if (train.parts.some(part => part.orientation === 'tower')) {
                    return reject(
                        'Lay the tower horizontally or vertically before regrouping.',
                    )
                }

                // A bounding box or a total would accept holes, L shapes and
                // overlaps; regrouping must preserve the exact cell set.
                const rectangle = tiledRectangle(train)

                if (!rectangle) {
                    return reject(combined
                        ? 'The selected rods must fill a rectangle exactly, with no gaps and no overlaps.'
                        : 'Select one object that completely fills a rectangle, ' +
                        'with no gaps and no overlaps.',
                    )
                }

                const reading = areaGroupReading(rectangle, action.grouping)

                if (!reading) {
                    return reject('This area cannot be grouped.')
                }

                const parts = areaGroupParts(rectangle, action.grouping)

                // Groups larger than one rod: one independent train per group.
                if (!parts && policy.allowRectangles) {
                    const groups = areaGroupTrains(rectangle, action.grouping, train.anchor)
                    if (!groups) return reject('This area cannot be grouped.')
                    const result = validate([...rest, ...groups])
                    return result.allowed ? result : reject(`Cannot regroup this area. ${result.reason}`)
                }

                if (!parts) {
                    return reject(
                        `A group of ${reading.unitsPerGroup} square units needs ` +
                        `a ${reading.unitsPerGroup}-rod, and rods are valued 1–10. ` +
                        'Group the whole instead to show these parts flat.',
                    )
                }

                train.parts = parts

                const result = validate(combined ? [...rest, train] : current)

                return result.allowed
                    ? result
                    : reject(`Cannot regroup this area. ${result.reason}`)
            }

            case 'board-transform': {
                if (!policy.planTransform) return reject('This board has no such command.')
                const planned = policy.planTransform(current, [...selectedIds], action.transform)
                if (!planned.allowed) return planned

                const removed = new Set(planned.remove)
                // Added trains always get fresh IDs, whatever the planner wrote.
                return validate([
                    ...current.filter(train => !removed.has(train.id)),
                    ...planned.add.map(train => ({
                        ...train,
                        id: '',
                        anchor: { ...train.anchor },
                        parts: train.parts.map(part => ({ ...part, offset: { ...part.offset } })),
                    })),
                ])
            }

            case 'cancel-zero-pair': {
                // Only the two targets, exactly as the preview captured them.
                const expectedIds = new Set(action.expectedInputs.map(train => train.id))
                if (
                    expectedIds.size !== action.expectedInputs.length ||
                    expectedIds.size !== selectedIds.size ||
                    [...selectedIds].some(id => !expectedIds.has(id)) ||
                    zeroPairBaseline(action.expectedInputs, ids) !== zeroPairBaseline(selected, ids)
                ) {
                    return reject(zeroPairReasons.stale)
                }

                const planned = planZeroPair(current, [...selectedIds], {
                    enabled: policy.allowZeroPairCancellation === true,
                })
                if (!planned.allowed) return planned

                return validate(applyZeroPairPlan(current, planned.plan))
            }

            case 'ungroup': {
                const released: RodTrain[] = []

                for (const train of selected) {
                    const result = releaseTrain(train)
                    if (!result.allowed) return result
                    released.push(...result.value.map(piece =>
                        train.materialRole
                            ? { ...piece, materialRole: train.materialRole }
                            : piece,
                    ))
                }

                return validate([
                    ...current.filter(train => !selectedIds.has(train.id)),
                    ...released,
                ])
            }
        }
    }
    

    function check(
        ids: readonly string[],
        action: SceneAction,
    ): SceneResult {
        const result = build(ids, action)

        return result.allowed ? { allowed: true } : result
    }

    function apply(
        ids: readonly string[],
        action: SceneAction,
    ): SceneApplyResult {
        // Rebuild and recheck against the scene as it exists now.
        const result = build(ids, action)

        if (!result.allowed) {
            message.value = result.reason
            return result
        }

        const createdIds: string[] = []
        const occupiedIds = new Set(
            result.trains
                .filter(train => train.id !== '')
                .map(train => train.id),
        )

        const committed = result.trains.map(train => {
            if (train.id) return train

            let id: string

            do {
                id = `train-${nextId++}`
            } while (occupiedIds.has(id))

            occupiedIds.add(id)
            createdIds.push(id)

            return { ...train, id }
        })

        const existingIds = new Set(committed.map(train => train.id))

        const selectsCreatedTrains =
            action.type === 'board-transform' ||
            action.type === 'make-train' ||
            action.type === 'make-rectangle' ||
            action.type === 'ungroup' ||
            (action.type === 'regroup-area' && createdIds.length > 0)

        const nextSelection = action.type === 'regroup-addends'
            ? new Set(createdIds.slice(0, 1))
            : selectsCreatedTrains
            ? new Set(createdIds)
            : new Set(
                [...selection.value].filter(id => existingIds.has(id)),
            )

        trains.value = committed
        selection.value = nextSelection

        turnMemory.keep(existingIds)
        for (const turn of result.turns ?? []) {
            const train = committed.find(item => item.id === turn.id)
            if (train) turnMemory.remember(turn.id, { ...turn, state: trainState(train) })
        }

        message.value = ''
        return { allowed: true, createdIds }
    }

    function getAddendChoices(id: string): AddendChoice[] {
        const train = trains.value.find(train => train.id === id)
        // Mixed signs have no finite, instructional list of splits yet.
        if (!train || trainSignKind(train) === 'mixed') return []

        return signedAddendPairs(trainSignedTotal(train)).map(pair => ({
            pair,
            result: check([id], {
                type: 'regroup-addends',
                pair,
            }),
        }))
    }

    function getFactorChoices(id: string): FactorChoice[] {
        const train = trains.value.find(train => train.id === id)
        if (!train || trainSignKind(train) === 'mixed') return []

        return factorShapes(trainMagnitude(train), policy.regionBoundEdits).map(shape => ({
            shape,
            result: check([id], {
                type: 'regroup-factors',
                shape,
            }),
        }))
    }

    /**
     * Derived from the selected rectangle's own dimensions, never from a
     * denominator: a numerator rectangle may fill only part of a larger whole.
     */
    function getAreaGroupingChoices(id: string | readonly string[]): AreaGroupingChoice[] {
        const ids = typeof id === 'string' ? [id] : id
        const selected = trains.value.filter(train => ids.includes(train.id))
        if (!selected.length || selected.length !== new Set(ids).size) return []
        // Several rods count only where the board offers rectangles.
        if (selected.length > 1 && !policy.allowRectangles) return []
        const train = selected.length === 1 ? selected[0]! : combineTrains(selected)
        if (!train) return []

        const rectangle = tiledRectangle(train)
        if (!rectangle) return []

        const current = areaGroupingOf(train)

        return areaGroupReadings(rectangle).map(reading => ({
            reading,
            result: check(ids, {
                type: 'regroup-area',
                grouping: reading.grouping,
            }),
            active: current === reading.grouping,
        }))
    }

    /**
     * Rectangles the selection could become, each shape in both fills with the
     * one matching the selection's orientation first. `prefer` marks the shapes
     * that serve the board's purpose; they are listed first and flagged suggested.
     */
    function getRectangleChoices(ids: readonly string[], prefer?: (shape: FactorShape) => boolean): RectangleChoice[] {
        const selected = trains.value.filter(train => ids.includes(train.id))
        if (!selected.length || selected.length !== new Set(ids).size) return []
        if (selected.some(train => train.parts.some(part => part.orientation === 'tower'))) return []
        const area = selected.reduce((sum, train) => sum + train.parts.reduce((total, part) => total + part.value, 0), 0)
        const matching = selectionFill(selected)
        const fills: RectangleFill[] = matching === 'columns' ? ['columns', 'rows'] : ['rows', 'columns']
        return rectangleShapes(area, prefer).flatMap(shape => fills.map(fill => ({
            shape,
            fill,
            suggested: prefer?.(shape) === true,
            matchesSelection: fill === matching,
            result: check(ids, { type: 'make-rectangle', shape, fill }),
        })))
    }

    /**
     * The plan a preview shows. Read-only: committing goes through apply()
     * with 'cancel-zero-pair', which rebuilds and revalidates this plan.
     */
    function planZeroPairFor(ids: readonly string[]): ZeroPairResult {
        if (!policy.editable()) return { allowed: false, reason: 'Editing is unavailable.' }
        const planned = planZeroPair(trains.value, ids, {
            enabled: policy.allowZeroPairCancellation === true,
        })
        if (!planned.allowed) return planned
        const result = validateScene(applyZeroPairPlan(trains.value, planned.plan), policy)
        return result.allowed ? planned : result
    }

    function select(ids: readonly string[]): void {
        const existingIds = new Set(trains.value.map(train => train.id))
        selection.value = new Set(ids.filter(id => existingIds.has(id)))
    }

    function constrainMove(ids: readonly string[], delta: Point, direction?: Point): Point {
        const parts = trains.value.filter(train => ids.includes(train.id))
            .flatMap(trainFootprints)
        if (!parts.length) return { x: 0, y: 0 }
        const minX = -Math.min(...parts.map(part => part.x))
        const maxX = policy.columns - Math.max(...parts.map(part => part.x + part.width))
        const minY = -Math.min(...parts.map(part => part.y))
        const maxY = policy.rows - Math.max(...parts.map(part => part.y + part.depth))
        if (minX > maxX || minY > maxY) return { x: 0, y: 0 }
        if (policy.regions) {
            const selectedIds = new Set(ids)
            const selected = trains.value.filter(train => selectedIds.has(train.id))
            let best = { x: 0, y: 0 }
            let bestDistance = Number.POSITIVE_INFINITY
            let bestTravel = Number.POSITIVE_INFINITY

            // Mirror the layered rules so a preview never offers a destination
            // that settling would refuse.
            const layered = layeredActive() ? policy.layeredRoles! : null
            const layeredRegion = layered
                ? policy.regions.find(region => region.id === layered.regionId)
                : undefined
            const movesNumerator = layered !== null &&
                selected.some(train => layeredRoleOf(train, policy) === 'numerator')

            for (let y = Math.ceil(minY); y <= Math.floor(maxY); y++) {
                for (let x = Math.ceil(minX); x <= Math.floor(maxX); x++) {
                    const moved = selected.map(train => ({
                        ...train,
                        anchor: { x: train.anchor.x + x, y: train.anchor.y + y },
                    }))
                    const fits = moved.every(proposed =>
                        policy.regions!.some(region => trainFitsRegion(proposed, region)) &&
                        (!layeredRegion || proposed.materialRole === undefined ||
                            trainFitsRegion(proposed, layeredRegion)),
                    )
                    if (!fits) continue

                    if (movesNumerator) {
                        const candidate = trains.value.map(train =>
                            moved.find(item => item.id === train.id) ?? train,
                        )
                        const whole = layered!.wholeOf(candidate)
                        const inside = whole !== null && moved
                            .filter(train => layeredRoleOf(train, policy) === 'numerator')
                            .every(train => train.parts.every(part =>
                                contains(whole, partFootprint(part, train.anchor)),
                            ))
                        if (!inside) continue
                    }
                    const distance = (x - delta.x) ** 2 + (y - delta.y) ** 2
                    const travel = x * x + y * y
                    if (distance < bestDistance || (distance === bestDistance && travel < bestTravel)) {
                        best = { x: x || 0, y: y || 0 }
                        bestDistance = distance
                        bestTravel = travel
                    }
                }
            }
            return best
        }
        const x = Math.max(minX, Math.min(maxX, Math.round(delta.x)))
        if (!policy.trackRows) {
            return { x, y: Math.max(minY, Math.min(maxY, Math.round(delta.y))) }
        }
        const rows = policy.trackRows.map(row => row - parts[0]!.y)
            .filter(offset => parts.every(part => policy.trackRows!.includes(part.y + offset)))
        if (minX > maxX || !rows.length) return { x: 0, y: 0 }
        const candidates = direction?.y
            ? rows.filter(row => Math.sign(row) === Math.sign(direction.y))
            : rows
        const y = candidates.sort((a, b) =>
            Math.abs(a - delta.y) - Math.abs(b - delta.y) || Math.abs(a) - Math.abs(b),
        )[0] ?? 0
        return { x, y }
    }

    return {
        trains: readonly(trains),
        selection: readonly(selection),
        message: readonly(message),
        check,
        apply,
        checkReplacement,
        validateSnapshot: (source: SceneSnapshot): SceneResult => {
            const result = validateSnapshot(source, policy)
            return result.allowed ? { allowed: true } : result
        },
        replace,
        select,
        constrainMove,
        getAddendChoices,
        getFactorChoices,
        getAreaGroupingChoices,
        getRectangleChoices,
        planZeroPair: planZeroPairFor,
    }
}
