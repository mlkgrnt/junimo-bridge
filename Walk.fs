namespace JunimoBridge

open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.Xna.Framework
open StardewValley

/// 走位。
///
/// 两段式：先用游戏自己的 `isTilePassable` 跑一遍 BFS 求路径（**在游戏线程上算**），
/// 再交给 `Ops` 一帧走一格。这样既不会穿墙，也不会有「寻路失败还硬走直线」那种 bug。
module Walk =

    /// 严格可通行：地图图层 + 物体占格 + 建筑占位。
    ///
    /// 原生行走（按住方向键）会被游戏自己的碰撞挡住，所以路径不能穿物件；而瞬移版直接改
    /// `Position`，穿过去也没事。实测：不区分的话原生行走会一直卡在树/作物前。
    let private strictPassableAt (loc: GameLocation) (player: Farmer) (tx: int) (ty: int) : bool =
        ignore player

        try
            if not (loc.isTilePassable(xTile.Dimensions.Location(tx, ty), Game1.viewport)) then
                false
            else
                let v = Vector2(float32 tx, float32 ty)

                // 物体（含杂草/树枝/石头）占格就挡人
                if loc.Objects.ContainsKey v then
                    false
                elif (try not (loc.IsTileBlockedBy(v, StardewValley.CollisionMask.Buildings)) with _ -> true) = false then
                    false
                else
                    // 地形物：树 / 灌木 / 果树挡人；HoeDirt（耕地）和草丛能走。
                    // 用类型名判，别 :? 具体类（命名空间在版本间挪过，本项目已有先例）。
                    let terrainBlocks =
                        match loc.terrainFeatures.TryGetValue v with
                        | true, tf when not (isNull tf) ->
                            match tf.GetType().Name with
                            | "Tree"
                            | "Bush"
                            | "FruitTree" -> true
                            | _ -> false
                        | _ -> false

                    if terrainBlocks then
                        false
                    else
                        let largeBlocks =
                            try
                                loc.largeTerrainFeatures
                                |> Seq.exists (fun f -> not (isNull f) && f.Tile = v)
                            with _ ->
                                false

                        if largeBlocks then
                            false
                        else
                            // 大石头 / 大树桩：占的是一块矩形，不是单格
                            let clumpBlocks =
                                try
                                    loc.resourceClumps
                                    |> Seq.exists (fun cl ->
                                        not (isNull cl)
                                        && (cl.Tile = v
                                            || (tx >= int cl.Tile.X
                                                && tx < int cl.Tile.X + int cl.width.Value
                                                && ty >= int cl.Tile.Y
                                                && ty < int cl.Tile.Y + int cl.height.Value)))
                                with _ ->
                                    false

                            not clumpBlocks
        with _ ->
            false

    /// 四方向 BFS。终点即使不可站也允许（走到它旁边算到达，由调用方看 ok/arrived）。
    ///
    /// `strict` = true 时用**严格可通行**判定（地图图层 + 物体占格 + 建筑占位）：
    /// 原生行走（按住方向键）会被游戏自己的碰撞拦住，所以路径不能穿物件 —— 而
    /// 瞬移版可以（它直接改 Position）。实测：不区分的话原生行走会一直卡在树/作物前。
    let private findPath (loc: GameLocation) (player: Farmer) (start: Point) (goal: Point) (strict: bool) : Point list option =
        try
            let layer = loc.map.Layers.[0]
            let w, h = layer.LayerWidth, layer.LayerHeight

            if w <= 0 || h <= 0 then
                None
            elif start.X < 0 || start.Y < 0 || start.X >= w || start.Y >= h then
                None
            else
                let visited = Array2D.create w h false
                let parent = Array2D.create w h (Point(-1, -1))
                let queue = Queue<Point>()
                queue.Enqueue start
                visited.[start.X, start.Y] <- true
                let mutable found = start = goal
                let mutable guard = 0

                while queue.Count > 0 && not found && guard < 30000 do
                    guard <- guard + 1
                    let cur = queue.Dequeue()

                    for dx, dy in [ 1, 0; -1, 0; 0, 1; 0, -1 ] do
                        let nx, ny = cur.X + dx, cur.Y + dy

                        if nx >= 0 && ny >= 0 && nx < w && ny < h && not visited.[nx, ny] then
                            let passable =
                                if nx = goal.X && ny = goal.Y then true
                                elif strict then strictPassableAt loc player nx ny
                                else
                                    try
                                        loc.isTilePassable(xTile.Dimensions.Location(nx, ny), Game1.viewport)
                                    with _ ->
                                        false

                            if passable then
                                visited.[nx, ny] <- true
                                parent.[nx, ny] <- cur
                                queue.Enqueue(Point(nx, ny))

                                if nx = goal.X && ny = goal.Y then
                                    found <- true

                if not found then
                    None
                else
                    // 从终点回溯
                    let path = ResizeArray<Point>()
                    let mutable cur = goal

                    while cur <> start do
                        path.Add cur
                        let p = parent.[cur.X, cur.Y]

                        if p.X < 0 then
                            cur <- start
                        else
                            cur <- p

                    path.Reverse()
                    Some(List.ofSeq path)
        with _ ->
            None

    /// 一帧走一格的 stepper。`gap` 是每格之间停几帧（4 ≈ 12 格/秒，看起来像快走）。
    let private stepper (path: Point list) (goal: Point) (timeoutFrames: int) =
        let points = Array.ofList path
        let mutable index = 0
        let mutable gap = 0

        fun (frames: int) ->
            if frames > timeoutFrames then
                Some(
                    JObj
                        [ "ok", JBool false
                          "error", JStr "走位超时"
                          "x", Json.num (Game1.player.TilePoint.X)
                          "y", Json.num (Game1.player.TilePoint.Y) ]
                )
            elif index >= points.Length then
                let tile = Game1.player.TilePoint

                Some(
                    JObj
                        [ "ok", JBool true
                          "arrived", JBool(tile = goal)
                          "x", Json.num tile.X
                          "y", Json.num tile.Y
                          "steps", Json.num points.Length ]
                )
            elif gap > 0 then
                gap <- gap - 1
                None
            else
                let step = points.[index]
                let player = Game1.player
                // X 不对齐到格中心：Tile 由 bbox 中心算 ((X+32)/64)，X 加半格会把落点推到下一格（NagiBridge 的教训）
                player.Position <- Vector2(float32 (step.X * 64), float32 (step.Y * 64) + 32.0f)
                index <- index + 1
                gap <- 4

                if index >= points.Length then
                    let tile = player.TilePoint

                    Some(
                        JObj
                            [ "ok", JBool true
                              "arrived", JBool(tile = goal)
                              "x", Json.num tile.X
                              "y", Json.num tile.Y
                              "steps", Json.num points.Length ]
                    )
                else
                    None

    /// 终点站不住时退而求其次：找最近的一个能站的邻格。
    let private resolveGoal (loc: GameLocation) (x: int) (y: int) =
        let mapW = loc.map.Layers.[0].LayerWidth
        let mapH = loc.map.Layers.[0].LayerHeight

        let passable (tx: int) (ty: int) =
            tx >= 0
            && ty >= 0
            && tx < mapW
            && ty < mapH
            && (try
                    loc.isTilePassable(xTile.Dimensions.Location(tx, ty), Game1.viewport)
                with _ ->
                    false)

        if passable x y then
            Some(Point(x, y), true)
        else
            [ 0, -1; 0, 1; -1, 0; 1, 0; -1, -1; 1, -1; -1, 1; 1, 1 ]
            |> List.tryPick (fun (dx, dy) -> if passable (x + dx) (y + dy) then Some(Point(x + dx, y + dy), false) else None)

    /// 原生行走 stepper：**按住方向键**沿 BFS 路径走（而不是每帧把 Position 摆过去）。
    ///
    /// 为什么需要它：角色动画由 `Farmer.isMoving` 驱动，而 isMoving 就是
    /// `movementDirections.Count > 0` —— 逐格改 `Position` 永远不会置它，所以快走版人物
    /// 只会"滑行"、没有走路动画（实测；上游也有 PR 想做这件事）。按住方向键则由游戏
    /// 自己完成移动 + 走路动画 + 碰撞，观感就是真人走路（约 4 格/秒）。
    ///
    /// 收尾一律 `Input.release()`：每帧重发的 hold 都带 200ms deadline，就算这边
    /// 异常退出，按键也会自己松开，不会把角色卡在"一直往前走"。
    let private smoothStepper (path: Point list) (goal: Point) (timeoutFrames: int) (stallFrames: int) =
        let points = Array.ofList path
        let mutable index = 0
        let mutable lastTile = Point(-1, -1)
        let mutable still = 0

        let finish (ok: bool) (err: string option) =
            Input.release ()
            let tile = Game1.player.TilePoint

            let common =
                [ "x", Json.num tile.X; "y", Json.num tile.Y; "steps", Json.num index ]

            match err with
            | Some e -> JObj([ "ok", JBool false; "error", JStr e ] @ common)
            | None -> JObj([ "ok", JBool ok; "arrived", JBool(tile = goal) ] @ common)

        fun (frames: int) ->
            let player = Game1.player
            let tile = player.TilePoint
            let menuOpen =
                not (isNull Game1.activeClickableMenu) || not (isNull player.currentLocation.currentEvent)

            if frames > timeoutFrames then
                Some(finish false (Some "走位超时"))
            elif index >= points.Length then
                Some(finish true None)
            elif menuOpen then
                Some(finish false (Some "有菜单/事件打开，已停止走路"))
            else
                if tile <> lastTile then
                    lastTile <- tile
                    still <- 0
                else
                    still <- still + 1

                // 已经踩到（或走过了）当前路点就前进
                if tile = points.[index] then
                    index <- index + 1

                if index >= points.Length then
                    Some(finish true None)
                elif still > stallFrames then
                    let dbg =
                        sprintf
                            "tile=(%d,%d) next=(%d,%d) index=%d/%d"
                            tile.X
                            tile.Y
                            points.[min index (points.Length - 1)].X
                            points.[min index (points.Length - 1)].Y
                            index
                            points.Length

                    Some(finish false (Some(sprintf "连续 %d 帧没有前进（%s）" stallFrames dbg)))
                else
                    let next = points.[index]
                    let dx = next.X - tile.X
                    let dy = next.Y - tile.Y

                    let key =
                        if dx > 0 then "right"
                        elif dx < 0 then "left"
                        elif dy > 0 then "down"
                        elif dy < 0 then "up"
                        else ""

                    if key = "" then
                        None
                    else begin
                        Input.hold [ key ] 200 |> ignore
                        None
                    end

    /// 请求走位。路径在游戏线程上算，走的过程由 Ops 每帧推进。
    ///
    /// `paceMs` = 0 → 每帧传送一格的"快走"（12 格/秒、无动画，日常赶路用）；
    /// `paceMs` > 0 → 按住方向键的"原生行走"（有走路动画，约 4 格/秒，录制/演示用）。
    let run (x: int) (y: int) (timeoutMs: int) (paceMs: int) : J =
        let plan =
            Frame.post (fun () ->
                let player = Game1.player
                let loc = player.currentLocation
                let start = player.TilePoint

                match resolveGoal loc x y with
                | None -> Error(sprintf "(%d,%d) 站不住，旁边也没有能站的地方" x y)
                | Some(goal, exact) ->
                    if start = goal then
                        Ok([], goal, exact)
                    else
                        match findPath loc player start goal (paceMs > 0) with
                        | Some path -> Ok(path, goal, exact)
                        | None ->
                            let nbr =
                                [ "up", start.X, start.Y - 1
                                  "right", start.X + 1, start.Y
                                  "down", start.X, start.Y + 1
                                  "left", start.X - 1, start.Y ]
                                |> List.map (fun (n, tx, ty) ->
                                    sprintf "%s:%b" n (strictPassableAt loc player tx ty))
                                |> String.concat " "

                            let hint =
                                if paceMs > 0 then
                                    "（原生行走不能穿过树木/物件；改用 paceMs=0 的瞬移版，或换个目标）"
                                else
                                    ""

                            Error(sprintf "从 (%d,%d) 到 (%d,%d) 找不到可走的路径%s [nbr %s]" start.X start.Y goal.X goal.Y hint nbr))

        if not (plan.Wait 1500) then
            JObj [ "ok", JBool false; "error", JStr "求路径超时" ]
        else
            match plan.Result with
            | Error message -> JObj [ "ok", JBool false; "error", JStr message ]
            | Ok(path, goal, exact) ->
                let baseFields =
                    if exact then
                        []
                    else
                        [ "requested", JObj [ "x", Json.num x; "y", Json.num y ]
                          "reason", JStr "目标格站不住，走到最近的可站格" ]

                if path.IsEmpty then
                    JObj(
                        [ "ok", JBool true
                          "arrived", JBool exact
                          "x", Json.num goal.X
                          "y", Json.num goal.Y
                          "steps", Json.num 0 ]
                        @ baseFields
                    )
                else
                    let timeoutFrames = max 30 (timeoutMs / 17)

                    let walking =
                        if paceMs > 0 then
                            // 卡住阈值：至少 1.5 格的时间（一格约 paceMs），再给个下限
                            let stallFrames = max 24 ((paceMs * 3) / 17)
                            Ops.run (smoothStepper path goal timeoutFrames stallFrames)
                        else
                            Ops.run (stepper path goal timeoutFrames)

                    // 不管成没成，虚拟按键都要松开（smoothStepper 自己也松，双保险）
                    let result =
                        try
                            Ops.await walking timeoutMs
                        finally
                            Input.release ()

                    match result with
                    | JObj fields -> JObj(fields @ baseFields)
                    | other -> other
